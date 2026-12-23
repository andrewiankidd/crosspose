using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// Keeps the podman API socket up inside the crosspose WSL distro. Docker Compose, as podman's compose provider, talks to podman
/// through it; the Alpine distro has no systemd to start it, so it is gone after every distro restart until this check starts it again.
/// </summary>
public sealed class PodmanApiSocketCheck : ICheckFix
{
    // Rootful podman listens on /run/podman, rootless on the user's runtime dir, matching what podman compose hands its provider.
    public const string SocketVar =
        "if [ \"$(id -u)\" = 0 ]; then s=/run/podman/podman.sock; else s=\"${XDG_RUNTIME_DIR:-/run/user/$(id -u)}/podman/podman.sock\"; fi\n";

    public const string ProbeScript = SocketVar +
        "[ -S \"$s\" ] && podman --url \"unix://$s\" version >/dev/null 2>&1 && echo \"UP=$s\" || echo \"DOWN=$s\"\n";

    public const string StartScript = SocketVar +
        "mkdir -p \"$(dirname \"$s\")\"\n" +
        "rm -f \"$s\"\n" +
        "setsid nohup podman system service --time=0 \"unix://$s\" >/dev/null 2>&1 </dev/null &\n" +
        "i=0; while [ $i -lt 20 ]; do [ -S \"$s\" ] && podman --url \"unix://$s\" version >/dev/null 2>&1 && { echo \"UP=$s\"; exit 0; }; i=$((i+1)); sleep 0.5; done\n" +
        "echo \"DOWN=$s\"; exit 1\n";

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

    public static (bool Up, string? Socket) ParseProbe(string? output)
    {
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("UP=", StringComparison.Ordinal)) return (true, line[3..]);
            if (line.StartsWith("DOWN=", StringComparison.Ordinal)) return (false, line[5..]);
        }
        return (false, null);
    }

    private static Task<ProcessResult> RunScriptAsync(ProcessRunner runner, string script, CancellationToken cancellationToken) =>
        runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -e sh -s", stdin: script, cancellationToken: cancellationToken);
}
