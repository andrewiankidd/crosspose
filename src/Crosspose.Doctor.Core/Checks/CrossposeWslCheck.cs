using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Linq;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// Ensures a dedicated Alpine-based WSL instance exists (default name: crosspose-data).
/// </summary>
public sealed class CrossposeWslCheck : ICheckFix
{
    private const string DefaultTargetDistro = "crosspose-data";
    private const string DefaultUser = "crossposeuser";
    private const string DefaultPass = "crossposepassword";
    private const string ReleasesBaseUrl = AlpineRelease.MirrorBase + "/releases/x86_64/";
    private const string LatestReleasesManifestUrl = AlpineRelease.MirrorBase + "/releases/x86_64/latest-releases.yaml";
    private const string MiniRootTitle = "Mini root filesystem";
    private const string MiniRootFlavor = "alpine-minirootfs";
    private const string TargetArch = "x86_64";
    private const string RootFsRelativePath = @"wsl\cache\alpine-rootfs-" + AlpineRelease.Branch + ".tar";
    private const string VhdxFileName = "ext4.vhdx";

    public string Name => "crosspose-wsl-instance";
    public string Description => "Ensures the dedicated 'crosspose-data' Alpine WSL instance exists and is reachable.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var targetDistro = GetTargetDistro();
        var user = GetUser();

        var list = await runner.RunAsync("wsl", "-l -v", cancellationToken: cancellationToken);
        if (!list.IsSuccess)
        {
            return CheckResult.Failure("Unable to query WSL distributions. Ensure WSL is enabled.");
        }

        if (!DistroExists(list.StandardOutput, targetDistro))
        {
            return CheckResult.Failure($"WSL distro '{targetDistro}' not found.");
        }

        var probe = await Crosspose.Core.Orchestration.WslProbe.ProbeAsync(runner, targetDistro, cancellationToken: cancellationToken);
        if (!probe.Responsive)
        {
            logger.LogWarning("event=doctor.wsl.distro_unresponsive distro={Distro} hung={Hung}", targetDistro, probe.Hung);
            return CheckResult.Failure(probe.Detail);
        }

        var auth = await runner.RunAsync("wsl", $"-d {targetDistro} --user {user} -- echo ok", cancellationToken: cancellationToken);
        if (!auth.IsSuccess)
        {
            return CheckResult.Failure($"WSL distro '{targetDistro}' exists but user '{user}' login failed.");
        }

        var wantSparse = CrossposeEnvironment.WslSparseDisk;
        var vhdx = GetVhdxPath(targetDistro);
        if (AppDataLocator.IsPortableMode && IsInsideFolder(vhdx, AppDataLocator.AppDataPath))
            logger.LogWarning("event=doctor.crosspose_wsl.disk_in_portable_folder distro={Distro} vhdx={Vhdx} Deleting or replacing that folder deletes the distro; new imports go to {Root}.", targetDistro, vhdx, DiskRoot);
        if (!DiskMatchesSparseSetting(wantSparse, vhdx))
        {
            return CheckResult.Failure(wantSparse
                ? $"WSL distro '{targetDistro}' disk is not sparse, but compose.wsl.sparse-disk is on. Run the fix to enable sparse."
                : $"WSL distro '{targetDistro}' disk is sparse. WSL marks sparse VHDs unsafe (they can corrupt host NTFS and the distro's ext4), so crosspose leaves it off unless compose.wsl.sparse-disk is true. Run the fix to turn sparse off.");
        }

        return CheckResult.Success($"WSL distro '{targetDistro}' is available{(wantSparse ? ", sparse" : string.Empty)}, and user '{user}' can log in.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var targetDistro = GetTargetDistro();
        var user = GetUser();
        var pass = GetPass();

        // Triage before acting — use the lightest intervention that actually fixes the problem.
        // Only escalate to full unregister+reimport if nothing lighter works.

        var list = await runner.RunAsync("wsl", "-l -v", cancellationToken: cancellationToken);
        var distroExists = list.IsSuccess && DistroExists(list.StandardOutput, targetDistro);

        if (distroExists)
        {
            // Distro is registered. Try a terminate+reconnect first — handles crashed/hung distros.
            logger.LogInformation("Distro '{Distro}' is registered. Attempting terminate+reconnect before reimport.", targetDistro);
            await runner.RunAsync("wsl", $"--terminate {targetDistro}", cancellationToken: cancellationToken);

            var ping = await runner.RunAsync("wsl", $"-d {targetDistro} -- echo ok", cancellationToken: cancellationToken);
            if (ping.IsSuccess)
            {
                // Distro came back — check if the user issue needs fixing too.
                var auth = await runner.RunAsync("wsl", $"-d {targetDistro} --user {user} -- echo ok", cancellationToken: cancellationToken);
                if (auth.IsSuccess)
                {
                    var sparseOk = await EnsureSparseStateAsync(runner, logger, targetDistro, CrossposeEnvironment.WslSparseDisk, cancellationToken);
                    return FixResult.Success($"WSL distro '{targetDistro}' recovered via terminate+reconnect{(sparseOk ? string.Empty : "; the disk's sparse setting could not be changed")}.");
                }

                // User missing or broken — add user without touching the distro.
                logger.LogInformation("Distro '{Distro}' is accessible but user '{User}' is broken. Re-provisioning user.", targetDistro, user);
                await runner.RunAsync("wsl", $"-d {targetDistro} -- sh -c \"id -u {user} >/dev/null 2>&1 || adduser -D -s /bin/sh {user}\"", cancellationToken: cancellationToken);
                await runner.RunAsync("wsl", $"-d {targetDistro} -- sh -c \"echo '{user}:{pass}' | chpasswd\"", cancellationToken: cancellationToken);

                var authRetry = await runner.RunAsync("wsl", $"-d {targetDistro} --user {user} -- echo ok", cancellationToken: cancellationToken);
                if (authRetry.IsSuccess)
                    return FixResult.Success($"Re-provisioned user '{user}' in existing distro '{targetDistro}'.");

                logger.LogWarning("User re-provision failed — distro may be corrupt. Proceeding to full reimport.");
            }
            else
            {
                logger.LogWarning("Distro '{Distro}' did not recover after terminate. Proceeding to full reimport.", targetDistro);
            }
        }

        // Full reimport — distro missing or unrecoverable.
        logger.LogInformation("Performing full reimport of '{Distro}'.", targetDistro);
        _ = await runner.RunAsync("wsl", $"--unregister {targetDistro}", cancellationToken: cancellationToken);

        var (rootFsPath, rootFsError) = await EnsureAlpineRootFsAsync(logger, cancellationToken);
        if (rootFsPath is null)
            return FixResult.Failure($"Unable to retrieve Alpine rootfs for import. {rootFsError}");

        var targetRoot = PrepareTargetDirectory(targetDistro);
        var import = await runner.RunAsync("wsl", $"--import {targetDistro} \"{targetRoot}\" \"{rootFsPath}\" --version 2", cancellationToken: cancellationToken);
        if (!import.IsSuccess)
        {
            var importError = string.IsNullOrWhiteSpace(import.StandardError) ? import.StandardOutput : import.StandardError;
            return FixResult.Failure($"Failed to import {targetDistro}: {importError}");
        }

        var wantSparse = CrossposeEnvironment.WslSparseDisk;
        var sparseApplied = !wantSparse || await EnsureSparseStateAsync(runner, logger, targetDistro, true, cancellationToken);

        await runner.RunAsync("wsl", $"-d {targetDistro} -- sh -c \"id -u {user} >/dev/null 2>&1 || adduser -D -s /bin/sh {user}\"", cancellationToken: cancellationToken);
        await runner.RunAsync("wsl", $"-d {targetDistro} -- sh -c \"echo '{user}:{pass}' | chpasswd\"", cancellationToken: cancellationToken);

        return FixResult.Success($"Reimported WSL distro '{targetDistro}' with user '{user}'{(!wantSparse ? string.Empty : sparseApplied ? " (sparse disk)" : "; sparse could not be enabled")}.");
    }

    /// <summary>Where a new distro is imported: compose.wsl.disk-dir, else %APPDATA%\crosspose\wsl, never a portable or bundle folder that may be deleted.</summary>
    public static string DiskRoot => CrossposeEnvironment.WslDiskDir ?? Path.Combine(AppDataLocator.UserDataPath, "wsl");

    public static string GetVhdxPath(string distroName)
        => ResolveVhdxPath(RegisteredBasePath(distroName), DiskRoot, distroName);

    /// <summary>The registered distro's own folder wins, so disks imported elsewhere by older versions keep working.</summary>
    public static string ResolveVhdxPath(string? registeredBasePath, string diskRoot, string distroName)
        => Path.Combine(string.IsNullOrWhiteSpace(registeredBasePath) ? Path.Combine(diskRoot, distroName) : registeredBasePath, VhdxFileName);

    /// <summary>The folder WSL registered for the distro (HKCU Lxss BasePath), or null.</summary>
    public static string? RegisteredBasePath(string distroName)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var lxss = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
        if (lxss is null) return null;
        foreach (var id in lxss.GetSubKeyNames())
        {
            using var key = lxss.OpenSubKey(id);
            if (!string.Equals(key?.GetValue("DistributionName") as string, distroName, StringComparison.OrdinalIgnoreCase)) continue;
            var basePath = key?.GetValue("BasePath") as string;
            return string.IsNullOrWhiteSpace(basePath) ? null : basePath.Replace(@"\\?\", string.Empty);
        }
        return null;
    }

    /// <summary>True when the disk sits inside a portable or bundle data folder, which deleting or replacing that folder would orphan.</summary>
    public static bool IsInsideFolder(string vhdxPath, string folder)
    {
        var full = Path.GetFullPath(vhdxPath);
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSparseFile(string path)
        => !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.SparseFile) != 0;

    private static bool IsDiskSparse(string distroName)
        => IsSparseFile(GetVhdxPath(distroName));

    /// <summary>True when the vhdx's sparse flag matches the setting; a missing vhdx always matches.</summary>
    public static bool DiskMatchesSparseSetting(bool wantSparse, string vhdxPath)
        => !File.Exists(vhdxPath) || IsSparseFile(vhdxPath) == wantSparse;

    private static async Task<bool> EnsureSparseStateAsync(ProcessRunner runner, ILogger logger, string distroName, bool wantSparse, CancellationToken cancellationToken)
    {
        if (DiskMatchesSparseSetting(wantSparse, GetVhdxPath(distroName))) return true;
        if (!wantSparse) return await ReclaimAsNonSparseAsync(runner, logger, distroName, cancellationToken) && DiskMatchesSparseSetting(false, GetVhdxPath(distroName));
        return await SetSparseAsync(runner, logger, distroName, "true --allow-unsafe", cancellationToken) && IsDiskSparse(distroName);
    }

    private const long ReclaimMarginBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Export/import needs room for a tar as large as the disk's allocated data, plus a margin.</summary>
    public static bool HasRoomForReclaim(long allocatedBytes, long freeBytes) => freeBytes >= allocatedBytes + ReclaimMarginBytes;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);

    /// <summary>Bytes the file occupies on disk (less than its length when sparse); falls back to the length.</summary>
    public static long GetAllocatedBytes(string path)
    {
        if (!File.Exists(path)) return 0;
        if (OperatingSystem.IsWindows())
        {
            var low = GetCompressedFileSizeW(path, out var high);
            if (low != uint.MaxValue || System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 0)
                return ((long)high << 32) | low;
        }
        return new FileInfo(path).Length;
    }

    // `--set-sparse false` allocates the vhdx's full virtual length; export/import writes only the data and needs no admin.
    private static async Task<bool> ReclaimAsNonSparseAsync(ProcessRunner runner, ILogger logger, string distroName, CancellationToken cancellationToken)
    {
        var vhdx = GetVhdxPath(distroName);
        var distroDir = Path.GetDirectoryName(vhdx)!;
        var allocated = GetAllocatedBytes(vhdx);
        var free = new DriveInfo(Path.GetPathRoot(distroDir)!).AvailableFreeSpace;
        if (!HasRoomForReclaim(allocated, free))
        {
            logger.LogWarning("event=doctor.crosspose_wsl.reclaim_no_space distro={Distro} allocated_bytes={Allocated} free_bytes={Free}", distroName, allocated, free);
            return false;
        }

        await StopContainersAndTerminateAsync(runner, distroName, cancellationToken);
        var tar = Path.Combine(Path.GetDirectoryName(distroDir)!, $"{distroName}-reclaim.tar");
        File.Delete(tar);
        var export = await runner.RunAsync("wsl", $"--export {distroName} \"{tar}\"", cancellationToken: cancellationToken);
        var list = export.IsSuccess && File.Exists(tar) && new FileInfo(tar).Length > 0
            ? await runner.RunAsync("tar", $"-tf \"{tar}\"", cancellationToken: cancellationToken)
            : null;
        if (list is null || !list.IsSuccess)
        {
            logger.LogWarning("event=doctor.crosspose_wsl.reclaim_export_failed distro={Distro} exit={Exit}", distroName, list?.ExitCode ?? export.ExitCode);
            File.Delete(tar);
            return false;
        }

        await runner.RunAsync("wsl", $"--unregister {distroName}", cancellationToken: cancellationToken);
        Directory.CreateDirectory(distroDir);
        var import = await runner.RunAsync("wsl", $"--import {distroName} \"{distroDir}\" \"{tar}\" --version 2", cancellationToken: cancellationToken);
        if (!import.IsSuccess)
        {
            logger.LogError("event=doctor.crosspose_wsl.reclaim_import_failed distro={Distro} exit={Exit} export={Tar} Re-import it with: wsl --import {Distro2} \"{Dir}\" \"{Tar2}\" --version 2", distroName, import.ExitCode, tar, distroName, distroDir, tar);
            return false;
        }

        File.Delete(tar);
        logger.LogInformation("Reclaimed '{Distro}': vhdx now {Bytes} bytes and not sparse.", distroName, new FileInfo(vhdx).Length);
        return true;
    }

    private static async Task StopContainersAndTerminateAsync(ProcessRunner runner, string distroName, CancellationToken cancellationToken)
    {
        // Stop containers and flush before terminating: stopping WSL under running containers has zeroed podman's storage.
        await runner.RunAsync("wsl", $"-d {distroName} -u root -e sh -c \"podman stop -a -t 30 >/dev/null 2>&1; sync\"", cancellationToken: cancellationToken);
        await runner.RunAsync("wsl", $"--terminate {distroName}", cancellationToken: cancellationToken);
    }

    private static async Task<bool> SetSparseAsync(ProcessRunner runner, ILogger logger, string distroName, string sparseArgs, CancellationToken cancellationToken)
    {
        await StopContainersAndTerminateAsync(runner, distroName, cancellationToken);
        var result = await runner.RunAsync("wsl", $"--manage {distroName} --set-sparse {sparseArgs}", cancellationToken: cancellationToken);
        if (!result.IsSuccess)
        {
            logger.LogInformation("'{Distro}' VHD is still held by the WSL VM. Shutting WSL down and retrying.", distroName);
            await runner.RunAsync("wsl", "--shutdown", cancellationToken: cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(8), cancellationToken);
            result = await runner.RunAsync("wsl", $"--manage {distroName} --set-sparse {sparseArgs}", cancellationToken: cancellationToken);
        }

        if (!result.IsSuccess)
        {
            logger.LogWarning("event=doctor.crosspose_wsl.set_sparse_failed distro={Distro} sparse={Sparse} error={Error}", distroName, sparseArgs, string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError);
            return false;
        }

        return true;
    }

    private static bool DistroExists(string listOutput, string name)
    {
        if (string.IsNullOrWhiteSpace(listOutput)) return false;
        listOutput = listOutput.Replace("\0", string.Empty);
        var lines = listOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("NAME", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("The ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Install", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    private static string GetTargetDistro() => CrossposeEnvironment.WslDistro;

    private static string GetUser() => CrossposeEnvironment.WslUser;

    private static string GetPass() => CrossposeEnvironment.WslPassword;

    private static async Task<(string? Path, string? Error)> EnsureAlpineRootFsAsync(ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var targetPath = AppDataLocator.GetPreferredFilePath(RootFsRelativePath);
            if (File.Exists(targetPath))
            {
                return (targetPath, null);
            }

            var downloadPath = Path.Combine(Path.GetDirectoryName(targetPath)!, "alpine-rootfs.tar.gz");
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            using var http = new HttpClient();
            var (fileName, manifestError) = await GetLatestMiniRootFsFileNameAsync(http, logger, cancellationToken).ConfigureAwait(false);
            if (fileName is null)
            {
                return (null, manifestError ?? "Mini rootfs entry not found in releases manifest.");
            }

            var downloadUrl = $"{ReleasesBaseUrl}{fileName}";
            logger.LogInformation("Downloading Alpine rootfs from {Url}", downloadUrl);
            using (var response = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var download = File.Create(downloadPath);
                await responseStream.CopyToAsync(download, cancellationToken).ConfigureAwait(false);
            }

            await using (var source = File.OpenRead(downloadPath))
            await using (var gzip = new GZipStream(source, CompressionMode.Decompress))
            await using (var target = File.Create(targetPath))
            {
                await gzip.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }

            File.Delete(downloadPath);
            logger.LogInformation("Cached Alpine rootfs at {Path}", targetPath);
            return (targetPath, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to download Alpine rootfs.");
            return (null, ex.Message);
        }
    }

    private static string PrepareTargetDirectory(string distroName)
    {
        var targetRoot = Path.Combine(DiskRoot, distroName);
        if (Directory.Exists(targetRoot))
        {
            if (Directory.GetFileSystemEntries(targetRoot).Length > 0)
            {
                Directory.Delete(targetRoot, recursive: true);
            }
        }
        Directory.CreateDirectory(targetRoot);
        return targetRoot;
    }

    private static async Task<(string? FileName, string? Error)> GetLatestMiniRootFsFileNameAsync(HttpClient http, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(LatestReleasesManifestUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var yaml = await reader.ReadToEndAsync().ConfigureAwait(false);

            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();

            var entries = deserializer.Deserialize<List<AlpineReleaseEntry>>(yaml);
            var match = entries?
                .FirstOrDefault(entry =>
                    (entry.Title?.Equals(MiniRootTitle, StringComparison.OrdinalIgnoreCase) == true ||
                     entry.Flavor?.Equals(MiniRootFlavor, StringComparison.OrdinalIgnoreCase) == true) &&
                    entry.Arch?.Equals(TargetArch, StringComparison.OrdinalIgnoreCase) == true &&
                    !string.IsNullOrWhiteSpace(entry.File));

            if (match?.File is null)
            {
                logger.LogWarning("Mini rootfs entry not found in Alpine releases manifest.");
                return (null, "Mini rootfs entry not found in releases manifest.");
            }

            logger.LogInformation("Latest Alpine mini rootfs release: {File}", match.File);
            return (match.File, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read Alpine releases manifest.");
            return (null, ex.Message);
        }
    }

    private sealed class AlpineReleaseEntry
    {
        [YamlMember(Alias = "title")]
        public string? Title { get; set; }

        [YamlMember(Alias = "arch")]
        public string? Arch { get; set; }

        [YamlMember(Alias = "flavor")]
        public string? Flavor { get; set; }

        [YamlMember(Alias = "file")]
        public string? File { get; set; }
    }
}
