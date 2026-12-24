using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// Keeps the podman API socket up inside the crosspose WSL distro. Docker Compose, as podman's compose provider, talks to podman
/// through it; the Alpine distro has no systemd to start it, so it is gone after every distro restart until this check starts it again.
/// </summary>
public sealed class PodmanApiSocketCheck : ICheckFix
{
    public const string SocketVar = PodmanApiSocket.SocketVar;
    public const string ProbeScript = PodmanApiSocket.ProbeScript;
    public const string StartScript = PodmanApiSocket.StartScript;

    public string Name => "podman-api-socket";
    public string Description => "Keeps the podman API socket running inside the crosspose WSL distro for Docker Compose.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;
    public bool AutoFix => true;
    public IReadOnlyList<string> AutoFixRequires => ["wsl", "podman-wsl"];
    public ContainerPlatforms Platforms => ContainerPlatforms.Linux;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        if (!CrossposeEnvironment.WslUsesDockerCompose)
            return CheckResult.Success("compose.wsl.compose-provider is podman-compose; the podman API socket is not needed.");

        var (up, socket) = ParseProbe((await RunScriptAsync(runner, ProbeScript, cancellationToken)).StandardOutput);
        return up
            ? CheckResult.Success($"podman API socket is up at {socket}.")
            : CheckResult.Failure($"podman API socket is not running{(socket is null ? string.Empty : $" at {socket}")}; Docker Compose cannot reach podman.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        if (!CrossposeEnvironment.WslUsesDockerCompose)
            return FixResult.Success("compose.wsl.compose-provider is podman-compose; nothing to do.");

        var result = await RunScriptAsync(runner, StartScript, cancellationToken);
        var (up, socket) = ParseProbe(result.StandardOutput);
        if (up) return FixResult.Success($"Started the podman API socket at {socket}.");

        logger.LogWarning("event=doctor.podman_api_socket.start_failed exit={ExitCode} socket={Socket}", result.ExitCode, socket);
        return FixResult.Failure("Could not start the podman API socket (podman system service).");
    }

    public static (bool Up, string? Socket) ParseProbe(string? output) => PodmanApiSocket.ParseProbe(output);

    private static Task<ProcessResult> RunScriptAsync(ProcessRunner runner, string script, CancellationToken cancellationToken) =>
        runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -e sh -s", stdin: script, cancellationToken: cancellationToken);
}
