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
        var installCommand = "apk update && apk add podman nftables";
        var result = await RunWslAsync(runner, cancellationToken, "-d", distro, "--", "sh", "-c", $"\"{installCommand}\"");
        if (!result.IsSuccess)
        {
            var error = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            return FixResult.Failure($"Failed to install podman inside '{distro}'. {error}");
        }

        return FixResult.Success("Installed podman and nftables inside the crosspose WSL distro.");
    }

    private static Task<ProcessResult> RunWslAsync(ProcessRunner runner, CancellationToken cancellationToken, params string[] args)
    {
        var wsl = new WslRunner(runner);
        return wsl.ExecAsync(args, cancellationToken: cancellationToken);
    }
}
