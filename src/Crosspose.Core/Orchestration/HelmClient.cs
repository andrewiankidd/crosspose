using System.IO.Compression;
using System.Formats.Tar;
using System.Net.Http;
using System.Text.Json;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Orchestration;

public sealed class HelmClient
{
    private readonly ProcessRunner _runner;
    private readonly ILogger _logger;
    private string? _helmPath;
    private static readonly HttpClient Http = new();
    private const string HelmVersion = "v3.15.4";

    public HelmClient(ProcessRunner runner, ILogger logger)
    {
        _runner = runner;
        _logger = logger;
    }

    public async Task EnsureHelmAsync(CancellationToken cancellationToken = default)
    {
        if (_helmPath is not null && File.Exists(_helmPath)) return;

        // Try PATH first
        var versionCheck = await _runner.RunAsync("helm", "version --short", cancellationToken: cancellationToken);
        if (versionCheck.IsSuccess)
        {
            _helmPath = "helm";
            return;
        }

        // Download to local tools folder
        var toolsDir = AppDataLocator.GetPreferredDirectory("helm");
        Directory.CreateDirectory(toolsDir);
        var isWindows = OperatingSystem.IsWindows();
        var targetExe = Path.Combine(toolsDir, isWindows ? "helm.exe" : "helm");
        if (File.Exists(targetExe))
        {
            _helmPath = targetExe;
            return;
        }

        var platform = isWindows
            ? "windows-amd64"
            : OperatingSystem.IsMacOS() ? "darwin-" + HelmArch() : "linux-" + HelmArch();
        var ext = isWindows ? "zip" : "tar.gz";
        var url = $"https://get.helm.sh/helm-{HelmVersion}-{platform}.{ext}";
        var tmpZip = Path.Combine(Path.GetTempPath(), $"helm-{HelmVersion}.{ext}");
        _logger.LogInformation("Downloading Helm {Version} from {Url}", HelmVersion, url);
        using (var resp = await Http.GetAsync(url, cancellationToken))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(tmpZip);
            await resp.Content.CopyToAsync(fs, cancellationToken);
        }

        _logger.LogInformation("Extracting Helm to {Dir}", toolsDir);
        if (isWindows)
        {
            ZipFile.ExtractToDirectory(tmpZip, toolsDir, overwriteFiles: true);
        }
        else
        {
            await using var gz = new GZipStream(File.OpenRead(tmpZip), CompressionMode.Decompress);
            await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(gz, toolsDir, overwriteFiles: true, cancellationToken);
        }

        var extracted = Path.Combine(toolsDir, platform, isWindows ? "helm.exe" : "helm");
        if (File.Exists(extracted))
        {
            File.Copy(extracted, targetExe, overwrite: true);
            if (!isWindows)
                File.SetUnixFileMode(targetExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            _helmPath = targetExe;
        }
        else if (File.Exists(targetExe))
        {
            _helmPath = targetExe;
        }
        else
        {
            throw new FileNotFoundException("Helm download did not produce helm.exe");
        }
    }

    private static string HelmArch() =>
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "amd64";

    private string HelmCommand => _helmPath ?? "helm";

    public Task<ProcessResult> RepoUpdateAsync(CancellationToken cancellationToken = default) =>
        _runner.RunAsync(HelmCommand, "repo update", cancellationToken: cancellationToken);

    public Task<ProcessResult> RepoAddAsync(string name, string url, string? username = null, string? password = null, CancellationToken cancellationToken = default)
    {
        var args = $"repo add {name} \"{url}\"";
        if (!string.IsNullOrWhiteSpace(username))
        {
            args += $" --username \"{username}\"";
        }
        if (!string.IsNullOrWhiteSpace(password))
        {
            args += $" --password \"{password}\"";
        }
        return _runner.RunAsync(HelmCommand, args, cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<HelmRepoEntry>> RepoListAsync(CancellationToken cancellationToken = default)
    {
        var result = await _runner.RunAsync(HelmCommand, "repo list -o json", cancellationToken: cancellationToken);
        return ParseArray<HelmRepoEntry>(result.StandardOutput);
    }

    public async Task<IReadOnlyList<HelmChartSearchEntry>> SearchRepoAsync(string repoName, CancellationToken cancellationToken = default)
    {
        var result = await _runner.RunAsync(HelmCommand, $"search repo {repoName} -o json", cancellationToken: cancellationToken);
        return ParseArray<HelmChartSearchEntry>(result.StandardOutput);
    }

    public async Task<IReadOnlyList<HelmChartSearchEntry>> SearchChartVersionsAsync(string chartFullName, CancellationToken cancellationToken = default)
    {
        var result = await _runner.RunAsync(HelmCommand, $"search repo {chartFullName} --versions -o json", cancellationToken: cancellationToken);
        return ParseArray<HelmChartSearchEntry>(result.StandardOutput);
    }

    public async Task<string> ShowValuesAsync(string chartFullName, string? version, CancellationToken cancellationToken = default)
    {
        var args = $"show values {chartFullName}";
        if (!string.IsNullOrWhiteSpace(version))
        {
            args += $" --version {version}";
        }
        var result = await _runner.RunAsync(HelmCommand, args, cancellationToken: cancellationToken);
        return result.StandardOutput ?? string.Empty;
    }

    /// <summary>Packages a chart directory into <paramref name="destinationDir"/>; returns the tgz path, or null when helm fails.</summary>
    public async Task<string?> PackageAsync(string chartDirectory, string destinationDir, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDir);
        var result = await _runner.RunAsync(HelmCommand, $"package \"{chartDirectory}\" --destination \"{destinationDir}\"", cancellationToken: cancellationToken);
        if (!result.IsSuccess)
        {
            _logger.LogWarning("event=helm.package_failed chart={Chart} error={Error}", chartDirectory, result.StandardError.Trim());
            return null;
        }
        return Directory.GetFiles(destinationDir, "*.tgz").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    /// <summary>
    /// Pulls a chart tgz into <paramref name="destinationDir"/> and returns the path of the
    /// downloaded file, or null if the pull failed.
    /// </summary>
    public async Task<string?> PullAsync(string chartRef, string? version, string destinationDir, Sources.SourceAuth? auth = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDir);
        var before = Directory.GetFiles(destinationDir, "*.tgz").ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Both Docker's credsStore ("desktop") and Helm's credsStore ("wincred") route credential
        // lookups through Windows Credential Manager, which fails in subprocess sessions with
        // "A specified logon session does not exist". Bypass entirely by writing a temp registry
        // config with no credsStore and pointing HELM_REGISTRY_CONFIG at it.
        Dictionary<string, string>? env = null;
        string? tempConfig = null;
        if (chartRef.StartsWith("oci://", StringComparison.OrdinalIgnoreCase) && auth is not null)
        {
            var password = auth.BearerToken ?? auth.Password;
            var username = auth.Username ?? (string.IsNullOrWhiteSpace(password) ? null : "00000000-0000-0000-0000-000000000000");
            if (!string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
            {
                var host = new Uri("https://" + chartRef["oci://".Length..]).Host;
                var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{username}:{password}"));
                var json = "{\"auths\":{\"" + host + "\":{\"auth\":\"" + b64 + "\"}}}";
                tempConfig = Path.Combine(Path.GetTempPath(), $"helm-reg-{Guid.NewGuid():N}.json");
                await File.WriteAllTextAsync(tempConfig, json, cancellationToken);
                env = new Dictionary<string, string> { ["HELM_REGISTRY_CONFIG"] = tempConfig };
            }
        }

        var args = $"pull \"{chartRef}\" --destination \"{destinationDir}\"";
        if (!string.IsNullOrWhiteSpace(version))
            args += $" --version \"{version}\"";

        var result = await _runner.RunAsync(HelmCommand, args, environment: env, cancellationToken: cancellationToken);
        if (tempConfig is not null) try { File.Delete(tempConfig); } catch { }
        if (!result.IsSuccess)
        {
            _logger.LogWarning("helm pull failed: {Error}", result.StandardError);
            return null;
        }

        var after = Directory.GetFiles(destinationDir, "*.tgz");
        return after.FirstOrDefault(f => !before.Contains(f))
            ?? after.OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    /// <summary>
    /// Extracts any <c>crosspose/values.yaml</c> and <c>crosspose/dekompose.yml</c> files
    /// bundled inside a chart tgz, writing them as chart-named siblings so that
    /// <c>FindChartSiblingFile</c> picks them up automatically. Existing sibling files are
    /// not overwritten (user customisations take precedence).
    /// </summary>
    public async Task ExtractCrossposeFilesAsync(string tgzPath, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(tgzPath)!;
        var baseName = Path.GetFileNameWithoutExtension(tgzPath);

        try
        {
            await using var fs = File.OpenRead(tgzPath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var tar = new TarReader(gz);

            TarEntry? entry;
            while ((entry = tar.GetNextEntry()) != null)
            {
                var name = entry.Name.Replace('\\', '/');
                var parts = name.Split('/');
                if (parts.Length < 2) continue;
                if (!parts[^2].Equals("crosspose", StringComparison.OrdinalIgnoreCase)) continue;

                var file = parts[^1];
                string? suffix = null;
                if (file.StartsWith("values", StringComparison.OrdinalIgnoreCase))
                    suffix = ".values";
                else if (file.StartsWith("dekompose", StringComparison.OrdinalIgnoreCase))
                    suffix = ".dekompose";
                if (suffix is null) continue;

                var ext = Path.GetExtension(file); // .yaml or .yml
                var destPath = Path.Combine(dir, baseName + suffix + ext);
                if (File.Exists(destPath)) continue;

                if (entry.DataStream is null) continue;
                using var ms = new MemoryStream();
                await entry.DataStream.CopyToAsync(ms, cancellationToken);
                await File.WriteAllBytesAsync(destPath, ms.ToArray(), cancellationToken);
                _logger.LogInformation("Extracted crosspose/{File} → {Dest}", file, Path.GetFileName(destPath));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to extract crosspose/ directory from {Tgz}", Path.GetFileName(tgzPath));
        }
    }

    private IReadOnlyList<T> ParseArray<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<T>();
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<List<T>>(json, options) ?? new List<T>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse helm json output.");
            return Array.Empty<T>();
        }
    }
}

public sealed class HelmRepoEntry
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
}

public sealed class HelmChartSearchEntry
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string App_Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    public string Display => string.IsNullOrWhiteSpace(Version) ? Name : $"{Name} ({Version})";
}
