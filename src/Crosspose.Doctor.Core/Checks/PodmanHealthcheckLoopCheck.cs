using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>Keeps the in-distro healthcheck loop running across WSL restarts (see <see cref="PodmanHealthcheckLoop"/>).</summary>
public sealed class PodmanHealthcheckLoopCheck : ICheckFix
{
    public string Name => "podman-healthcheck-loop";
    public string Description => "Keeps a loop in the crosspose WSL distro running podman healthchecks, which have no systemd timer there.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;
    public bool AutoFix => true;
    public IReadOnlyList<string> AutoFixRequires => ["wsl", "podman-wsl"];
    public ContainerPlatforms Platforms => ContainerPlatforms.Linux;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var (up, pid) = PodmanHealthcheckLoop.ParseState((await PodmanHealthcheckLoop.ProbeAsync(runner, cancellationToken)).StandardOutput);
        return up
            ? CheckResult.Success($"Healthcheck loop is running (pid {pid}).")
            : CheckResult.Failure("No healthcheck loop is running in the crosspose WSL distro; containers stay 'starting' and service_healthy dependents never start.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var result = await PodmanHealthcheckLoop.EnsureAsync(runner, cancellationToken);
        var (up, pid) = PodmanHealthcheckLoop.ParseState(result.StandardOutput);
        if (up) return FixResult.Success($"Started the healthcheck loop (pid {pid}).");
        logger.LogWarning("event=doctor.podman_healthcheck_loop.start_failed exit={ExitCode}", result.ExitCode);
        return FixResult.Failure("Could not start the healthcheck loop in the crosspose WSL distro.");
    }
}
