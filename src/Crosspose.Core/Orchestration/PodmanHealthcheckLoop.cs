using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;

namespace Crosspose.Core.Orchestration;

/// <summary>
/// The crosspose distro has no systemd, so podman never schedules container healthchecks: a container stays "starting" for good
/// and service_healthy dependents never start once <c>crosspose up -d</c> has returned. This keeps a detached loop in the distro
/// that runs every container's healthcheck; a pid file makes starting it idempotent.
/// </summary>
public static class PodmanHealthcheckLoop
{
    public const string PidFile = "/run/crosspose-healthchecks-v2.pid";
    public const string LegacyPidFile = "/run/crosspose-healthchecks.pid";
    public const int IntervalSeconds = 10;

    public const string ProbeScript =
        "p=$(cat " + PidFile + " 2>/dev/null); if [ -n \"$p\" ] && kill -0 \"$p\" 2>/dev/null; then echo \"UP=$p\"; else echo DOWN; fi\n";

    // Healthy and unhealthy containers are re-run too, so a container that stops answering turns unhealthy for autoheal.
    // Starting containers wait one interval first (PodmanHealthcheckDue).
    public static readonly string StartScript =
        "o=$(cat " + LegacyPidFile + " 2>/dev/null); if [ -n \"$o\" ]; then kill \"$o\" 2>/dev/null; rm -f " + LegacyPidFile + "; fi\n" +
        "p=$(cat " + PidFile + " 2>/dev/null); if [ -n \"$p\" ] && kill -0 \"$p\" 2>/dev/null; then echo \"UP=$p\"; exit 0; fi\n" +
        "setsid nohup sh -c 'while :; do for c in $(podman ps -q --filter health=healthy --filter health=unhealthy); do podman healthcheck run \"$c\" >/dev/null 2>&1; done; " +
        "podman ps -q --filter health=starting | " + PodmanHealthcheckDue.RunDueFromStdin + "; sleep " + IntervalSeconds + "; done' >/dev/null 2>&1 </dev/null &\n" +
        "echo $! > " + PidFile + "\n" +
        "sleep 1; kill -0 \"$(cat " + PidFile + ")\" 2>/dev/null && echo \"UP=$(cat " + PidFile + ")\" || { echo DOWN; exit 1; }\n";

    public static (bool Up, string? Pid) ParseState(string? output)
    {
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("UP=", StringComparison.Ordinal)) return (true, line[3..]);
            if (line == "DOWN") return (false, null);
        }
        return (false, null);
    }

    public static Task<ProcessResult> ProbeAsync(ProcessRunner runner, CancellationToken cancellationToken = default) =>
        RunAsRootAsync(runner, ProbeScript, cancellationToken);

    public static Task<ProcessResult> EnsureAsync(ProcessRunner runner, CancellationToken cancellationToken = default) =>
        RunAsRootAsync(runner, StartScript, cancellationToken);

    private static Task<ProcessResult> RunAsRootAsync(ProcessRunner runner, string script, CancellationToken cancellationToken) =>
        runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -u root -e sh -s", stdin: script, cancellationToken: cancellationToken);
}
