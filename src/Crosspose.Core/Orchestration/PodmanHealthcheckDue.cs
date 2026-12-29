using System.Globalization;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Orchestration;

/// <summary>
/// Docker and podman run a container's first healthcheck one interval after it starts. Running it sooner races the service's own
/// start: rabbitmq-diagnostics run as root writes a root-only .erlang.cookie before the server does, and the server exits with eacces.
/// </summary>
public static class PodmanHealthcheckDue
{
    public const int DefaultIntervalSeconds = 30;

    public const string InspectFormat = "{{.Name}} {{.State.StartedAt.Unix}} {{with .Config.Healthcheck}}{{.Interval.Seconds}}{{end}}";

    // Loop form for a script already inside sh -c '...': reads ids on stdin, runs each healthcheck that is due.
    public static readonly string RunDueFromStdin =
        "while read c; do set -- $(podman inspect --format \"{{.State.StartedAt.Unix}} {{with .Config.Healthcheck}}{{.Interval.Seconds}}{{end}}\" \"$c\" </dev/null 2>/dev/null); " +
        "iv=${2:-" + DefaultIntervalSeconds + "}; iv=${iv%.*}; [ \"${1:-0}\" -gt 0 ] && [ $(( $(date +%s) - $1 )) -ge \"${iv:-0}\" ] && podman healthcheck run \"$c\" </dev/null >/dev/null 2>&1; done";

    public static string Script(IEnumerable<string> names) =>
        "date +%s; podman inspect --format '" + InspectFormat + "' " +
        string.Join(' ', names.Select(n => "'" + n.Replace("'", "'\\''") + "'")) + " 2>/dev/null; true\n";

    /// <summary>Names whose healthcheck is due; null when the output has no clock line to compare against.</summary>
    public static IReadOnlyList<string>? Parse(string? output)
    {
        long? now = null;
        var due = new List<string>();
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var parts = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            if (now is null)
            {
                if (parts.Length == 1 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) now = n;
                continue;
            }
            if (parts.Length < 2 || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var started) || started <= 0) continue;
            var interval = parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : DefaultIntervalSeconds;
            if (now.Value - started >= interval) due.Add(parts[0].TrimStart('/'));
        }
        return now is null ? null : due;
    }

    public static async Task<IReadOnlyList<string>> FilterAsync(
        ProcessRunner runner, IReadOnlyList<string> names, ILogger? logger, CancellationToken cancellationToken = default)
    {
        if (names.Count == 0) return names;
        var result = await runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -e sh -s", stdin: Script(names), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var due = Parse(result.StandardOutput);
        if (due is not null) return due;
        logger?.LogWarning("event=podman.healthcheck.due_check_failed exit={Exit} Running every healthcheck now", result.ExitCode);
        return names;
    }
}
