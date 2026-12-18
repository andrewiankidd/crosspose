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
    private const string ReleasesBaseUrl = "https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases/x86_64/";
    private const string LatestReleasesManifestUrl = "https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases/x86_64/latest-releases.yaml";
    private const string MiniRootTitle = "Mini root filesystem";
    private const string MiniRootFlavor = "alpine-minirootfs";
    private const string TargetArch = "x86_64";
    private const string RootFsRelativePath = @"wsl\cache\alpine-rootfs.tar";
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

        var ping = await runner.RunAsync("wsl", $"-d {targetDistro} -- echo ok", cancellationToken: cancellationToken);
        if (!ping.IsSuccess)
        {
            return CheckResult.Failure($"WSL distro '{targetDistro}' is registered but not accessible.");
        }

        var auth = await runner.RunAsync("wsl", $"-d {targetDistro} --user {user} -- echo ok", cancellationToken: cancellationToken);
        if (!auth.IsSuccess)
        {
            return CheckResult.Failure($"WSL distro '{targetDistro}' exists but user '{user}' login failed.");
        }

        if (!IsDiskSparse(targetDistro))
        {
            return CheckResult.Failure($"WSL distro '{targetDistro}' disk is not sparse, so it never gives freed space back to the host. Run the fix to enable sparse.");
        }

        return CheckResult.Success($"WSL distro '{targetDistro}' is available, sparse, and user '{user}' can log in.");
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
                    var sparseOk = await EnsureSparseAsync(runner, logger, targetDistro, cancellationToken);
                    return FixResult.Success($"WSL distro '{targetDistro}' recovered via terminate+reconnect{(sparseOk ? string.Empty : "; sparse could not be enabled")}.");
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

        var sparseEnabled = await EnsureSparseAsync(runner, logger, targetDistro, cancellationToken);

        await runner.RunAsync("wsl", $"-d {targetDistro} -- sh -c \"id -u {user} >/dev/null 2>&1 || adduser -D -s /bin/sh {user}\"", cancellationToken: cancellationToken);
        await runner.RunAsync("wsl", $"-d {targetDistro} -- sh -c \"echo '{user}:{pass}' | chpasswd\"", cancellationToken: cancellationToken);

        return FixResult.Success($"Reimported WSL distro '{targetDistro}' with user '{user}'{(sparseEnabled ? " (sparse disk)" : "; sparse could not be enabled")}.");
    }

    public static string GetVhdxPath(string distroName)
        => Path.Combine(AppDataLocator.GetPreferredDirectory("wsl"), distroName, VhdxFileName);

    public static bool IsSparseFile(string path)
        => !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.SparseFile) != 0;

    private static bool IsDiskSparse(string distroName)
        => IsSparseFile(GetVhdxPath(distroName));

    private static async Task<bool> EnsureSparseAsync(ProcessRunner runner, ILogger logger, string distroName, CancellationToken cancellationToken)
    {
        if (IsDiskSparse(distroName)) return true;

        await runner.RunAsync("wsl", $"--terminate {distroName}", cancellationToken: cancellationToken);
        var result = await runner.RunAsync("wsl", $"--manage {distroName} --set-sparse true --allow-unsafe", cancellationToken: cancellationToken);
        if (!result.IsSuccess)
        {
            logger.LogInformation("'{Distro}' VHD is still held by the WSL VM. Shutting WSL down and retrying.", distroName);
            await runner.RunAsync("wsl", "--shutdown", cancellationToken: cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(8), cancellationToken);
            result = await runner.RunAsync("wsl", $"--manage {distroName} --set-sparse true --allow-unsafe", cancellationToken: cancellationToken);
        }

        if (!result.IsSuccess)
        {
            logger.LogWarning("Could not set '{Distro}' sparse: {Error}", distroName, string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError);
            return false;
        }

        return IsDiskSparse(distroName);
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
        var rootBase = AppDataLocator.GetPreferredDirectory("wsl");
        var targetRoot = Path.Combine(rootBase, distroName);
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
