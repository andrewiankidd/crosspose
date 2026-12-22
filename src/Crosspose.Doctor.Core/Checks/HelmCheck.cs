using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

public sealed class HelmCheck : ICheckFix
{
    public string Name => "helm";
    public string Description => "Required to fetch and render Helm charts before dekompose.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync("helm", "version --short", cancellationToken: cancellationToken);
        if (result.IsSuccess)
        {
            var versionLine = result.StandardOutput.Split(Environment.NewLine).FirstOrDefault()?.Trim();
            return CheckResult.Success(versionLine ?? "helm available.");
        }

        // PATH may not be refreshed in the current process (e.g. immediately after a winget install).
        // Try known install locations before declaring failure.
        var helmExe = ResolveHelmPath();
        if (helmExe is not null)
        {
            var probe = await runner.RunAsync(helmExe, "version --short", cancellationToken: cancellationToken);
            if (probe.IsSuccess)
            {
                var versionLine = probe.StandardOutput.Split(Environment.NewLine).FirstOrDefault()?.Trim();
                return CheckResult.Success(versionLine ?? $"helm available at {helmExe}.");
            }
        }

        return CheckResult.Failure(string.IsNullOrWhiteSpace(result.StandardError)
            ? "helm not available."
            : result.StandardError);
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        // Machines where winget is blocked by policy opt out with CROSSPOSE_NO_WINGET=1.
        if (Environment.GetEnvironmentVariable("CROSSPOSE_NO_WINGET") == "1")
        {
            return await DownloadHelmAsync(logger, cancellationToken);
        }

        if (!await WingetAvailable(runner, cancellationToken))
        {
            // A new Windows user gets winget only once App Installer is registered for them.
            await runner.RunAsync("powershell",
                "-NoProfile -Command \"Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\"",
                cancellationToken: cancellationToken);
        }

        if (!await WingetAvailable(runner, cancellationToken))
        {
            return await DownloadHelmAsync(logger, cancellationToken);
        }

        var result = await runner.RunAsync(
            "winget",
            "install -e --id Helm.Helm -h --source winget --accept-source-agreements --accept-package-agreements",
            cancellationToken: cancellationToken);

        if (result.IsSuccess)
            return FixResult.Success("Helm installed via winget.");

        // winget exits non-zero when the package is already up to date — treat that as success.
        var combined = (result.StandardOutput + result.StandardError).ToLowerInvariant();
        if (combined.Contains("no available upgrade") || combined.Contains("already installed") || combined.Contains("no newer package"))
            return FixResult.Success("Helm is already installed and up to date.");

        logger.LogWarning("event=doctor.helm.winget_failed exit={Exit} error={Error} Falling back to the release download.", result.ExitCode, result.StandardError.Trim());
        return await DownloadHelmAsync(logger, cancellationToken);
    }

    internal static string ToolsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "crosspose", "tools");

    // Without winget, fetch the official release zip, verify its published SHA-256, and put it on the user PATH.
    private static async Task<FixResult> DownloadHelmAsync(ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            var version = (await http.GetStringAsync("https://get.helm.sh/helm-latest-version", cancellationToken)).Trim();
            var zipName = $"helm-{version}-windows-amd64.zip";
            var zipBytes = await http.GetByteArrayAsync($"https://get.helm.sh/{zipName}", cancellationToken);
            var expected = (await http.GetStringAsync($"https://get.helm.sh/{zipName}.sha256sum", cancellationToken)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zipBytes));
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("event=doctor.helm.download_checksum_mismatch file={File}", zipName);
                return FixResult.Failure($"Downloaded {zipName} failed its SHA-256 check; not installed.");
            }

            Directory.CreateDirectory(ToolsDirectory);
            using (var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zipBytes)))
            {
                var entry = archive.Entries.First(e => e.Name.Equals("helm.exe", StringComparison.OrdinalIgnoreCase));
                System.IO.Compression.ZipFileExtensions.ExtractToFile(entry, Path.Combine(ToolsDirectory, "helm.exe"), overwrite: true);
            }

            var userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty;
            if (!userPath.Split(';').Contains(ToolsDirectory, StringComparer.OrdinalIgnoreCase))
            {
                Environment.SetEnvironmentVariable("PATH", string.IsNullOrEmpty(userPath) ? ToolsDirectory : $"{userPath};{ToolsDirectory}", EnvironmentVariableTarget.User);
            }
            return FixResult.Success($"Helm {version} installed to {ToolsDirectory} from get.helm.sh (SHA-256 verified).");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
        {
            logger.LogError("event=doctor.helm.download_failed error={Error}", ex.Message);
            return FixResult.Failure($"Downloading Helm from get.helm.sh failed: {ex.Message}");
        }
    }

    private static async Task<bool> WingetAvailable(ProcessRunner runner, CancellationToken token)
    {
        var result = await runner.RunAsync("winget", "--version", cancellationToken: token);
        return result.IsSuccess;
    }

    private static string? ResolveHelmPath()
    {
        var candidates = new[]
        {
            // Doctor's own download when winget is unavailable
            Path.Combine(ToolsDirectory, "helm.exe"),
            // Official installer / winget system-scope
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Helm", "helm.exe"),
            // Chocolatey
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin", "helm.exe"),
            // Scoop
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims", "helm.exe"),
            // User-scoped Programs
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Helm", "helm.exe"),
        };

        var direct = candidates.FirstOrDefault(File.Exists);
        if (direct is not null) return direct;

        // winget user-scoped installs land in a versioned subdirectory under WinGet\Packages.
        // Search it without needing to know the exact version.
        var wingetPackages = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Packages");

        if (Directory.Exists(wingetPackages))
        {
            foreach (var dir in Directory.GetDirectories(wingetPackages, "Helm.Helm*"))
            {
                var found = Directory.GetFiles(dir, "helm.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null) return found;
            }
        }

        // When running elevated the process PATH excludes user-level PATH additions.
        // Read the user PATH directly from the registry to catch those entries.
        try
        {
            if (!OperatingSystem.IsWindows())
                return null;

            var userPath = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Environment", "Path", null) as string;
            if (userPath is not null)
            {
                foreach (var dir in userPath.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var helmExe = Path.Combine(dir.Trim(), "helm.exe");
                    if (File.Exists(helmExe)) return helmExe;
                }
            }
        }
        catch
        {
            // Registry read is best-effort.
        }

        return null;
    }
}
