using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// Validates that podman is installed within the dedicated crosspose WSL distro.
/// </summary>
public sealed class PodmanWslCheck : ICheckFix
{
    public string Name => "podman-wsl";
    public string Description => "Ensures Podman and nftables are available inside the crosspose WSL distro.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var distro = CrossposeEnvironment.WslDistro;
        var result = await RunWslAsync(runner, cancellationToken, "-d", distro, "--", "podman", "--version");
        if (result.IsSuccess)
        {
            var firstLine = string.IsNullOrWhiteSpace(result.StandardOutput)
                ? "podman is available inside WSL."
                : result.StandardOutput.Trim().Split(Environment.NewLine)[0];
            if (TryParseMajor(firstLine, out var major) && major > AlpineRelease.MaxPodmanMajor)
            {
                logger.LogWarning("event=doctor.podman.version_unsupported distro={Distro} version={Version}", distro, firstLine);
                return CheckResult.Failure($"{firstLine} inside '{distro}' publishes ports without a listener, so Windows localhost cannot reach Linux containers. Fix pins the distro to Alpine {AlpineRelease.Branch} (Podman {AlpineRelease.MaxPodmanMajor}).");
            }
            // netavark needs nft for every container network; without it containers stay in Created.
            var nft = await RunWslAsync(runner, cancellationToken, "-d", distro, "--", "sh", "-c", "\"command -v nft\"");
            if (!nft.IsSuccess)
            {
                logger.LogWarning("event=doctor.podman.nft_missing distro={Distro}", distro);
                return CheckResult.Failure($"{firstLine}, but nftables (nft) is missing inside '{distro}', so container networks cannot start.");
            }
            return CheckResult.Success(firstLine);
        }

        var error = string.IsNullOrWhiteSpace(result.StandardError)
            ? $"podman not found inside '{distro}'."
            : result.StandardError.Trim();
        return CheckResult.Failure(error);
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var distro = CrossposeEnvironment.WslDistro;
        var mirror = AlpineRelease.MirrorBase;
        // Stop containers and drop Podman network state first: state written by a newer Podman breaks container DNS after a downgrade.
        var installCommand = $"(command -v podman >/dev/null && podman stop -a -t 5 >/dev/null 2>&1; podman network prune -f >/dev/null 2>&1; rm -rf /run/containers/networks/aardvark-dns; true) && printf '%s\\n' {mirror}/main {mirror}/community > /etc/apk/repositories && apk update && apk upgrade --available && apk add podman nftables";
        var result = await RunWslAsync(runner, cancellationToken, "-d", distro, "--", "sh", "-c", $"\"{installCommand}\"");
        if (!result.IsSuccess)
        {
            var error = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            return FixResult.Failure($"Failed to install podman inside '{distro}'. {error}");
        }

        return FixResult.Success($"Installed podman and nftables from Alpine {AlpineRelease.Branch} inside the crosspose WSL distro. If containers were running they were stopped: run crosspose up again.");
    }

    private static bool TryParseMajor(string versionLine, out int major)
    {
        major = 0;
        var token = versionLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        var dot = token.IndexOf('.');
        return dot > 0 && int.TryParse(token[..dot], out major);
    }

    private static Task<ProcessResult> RunWslAsync(ProcessRunner runner, CancellationToken cancellationToken, params string[] args)
    {
        var wsl = new WslRunner(runner);
        return wsl.ExecAsync(args, cancellationToken: cancellationToken);
    }
}
