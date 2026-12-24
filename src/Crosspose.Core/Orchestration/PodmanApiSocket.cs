using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;

namespace Crosspose.Core.Orchestration;

/// <summary>
/// The podman API socket inside the crosspose distro, which Docker Compose (as podman's compose provider) talks to podman through.
/// The Alpine distro has no systemd to start it, so it is gone after every distro or machine restart until something starts it.
/// </summary>
public static class PodmanApiSocket
{
    // Rootful podman listens on /run/podman, rootless on the user's runtime dir, matching what podman compose hands its provider.
    public const string SocketVar =
        "if [ \"$(id -u)\" = 0 ]; then s=/run/podman/podman.sock; else s=\"${XDG_RUNTIME_DIR:-/run/user/$(id -u)}/podman/podman.sock\"; fi\n";

    public const string ProbeScript = SocketVar +
        "[ -S \"$s\" ] && podman --url \"unix://$s\" version >/dev/null 2>&1 && echo \"UP=$s\" || echo \"DOWN=$s\"\n";

    public const string StartScript = SocketVar +
        "[ -S \"$s\" ] && podman --url \"unix://$s\" version >/dev/null 2>&1 && { echo \"UP=$s\"; exit 0; }\n" +
        "mkdir -p \"$(dirname \"$s\")\"\n" +
        "rm -f \"$s\"\n" +
        "setsid nohup podman system service --time=0 \"unix://$s\" >/dev/null 2>&1 </dev/null &\n" +
        "i=0; while [ $i -lt 20 ]; do [ -S \"$s\" ] && podman --url \"unix://$s\" version >/dev/null 2>&1 && { echo \"UP=$s\"; exit 0; }; i=$((i+1)); sleep 0.5; done\n" +
        "echo \"DOWN=$s\"; exit 1\n";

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

    public static Task<ProcessResult> ProbeAsync(ProcessRunner runner, CancellationToken cancellationToken = default) =>
        RunAsync(runner, ProbeScript, cancellationToken);

    /// <summary>Starts the socket unless it already answers; idempotent.</summary>
    public static Task<ProcessResult> EnsureAsync(ProcessRunner runner, CancellationToken cancellationToken = default) =>
        RunAsync(runner, StartScript, cancellationToken);

    private static Task<ProcessResult> RunAsync(ProcessRunner runner, string script, CancellationToken cancellationToken) =>
        runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -e sh -s", stdin: script, cancellationToken: cancellationToken);
}
