using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Orchestration;

public sealed record ServiceProblem(string Container, string Service, string Reason)
{
    public override string ToString() => $"{(string.IsNullOrEmpty(Service) ? Container : Service)}: {Reason} ({Container})";
}

/// <summary>
/// What a deployed podman project looks like once it settles: a service must be running and not unhealthy, a job
/// (label crosspose.job) must have exited 0. compose up returns as soon as it has started things, so this waits first.
/// </summary>
public static class ProjectHealth
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);

    internal static IReadOnlyList<PodmanContainerInfo> InProject(IEnumerable<PodmanContainerInfo> containers, string project) =>
        containers.Where(c => c.Project.Equals(project, StringComparison.OrdinalIgnoreCase) && !PodmanStartGate.IsRecreateTemporary(c.Name)).ToList();

    internal static bool IsSettled(IEnumerable<PodmanContainerInfo> containers) =>
        !containers.Any(c => c.State is "created" or "configured" or "initialized"
                             || (c.State == "running" && c.Status.Contains("(starting)", StringComparison.OrdinalIgnoreCase)));

    internal static IReadOnlyList<ServiceProblem> Problems(IEnumerable<PodmanContainerInfo> containers)
    {
        var problems = new List<ServiceProblem>();
        foreach (var c in containers.OrderBy(c => c.Service, StringComparer.OrdinalIgnoreCase))
        {
            var reason = c.State switch
            {
                "created" or "configured" or "initialized" => "never started (Created)",
                "exited" or "stopped" when c.IsJob && c.ExitCode == 0 => null,
                "exited" or "stopped" when c.IsJob => $"job failed (exit {c.ExitCode})",
                "exited" or "stopped" => $"stopped (Exited {c.ExitCode})",
                "running" when c.Status.Contains("(unhealthy)", StringComparison.OrdinalIgnoreCase) => "unhealthy",
                "running" when c.Status.Contains("(starting)", StringComparison.OrdinalIgnoreCase) => "still starting",
                "running" => null,
                _ => c.State
            };
            if (reason is not null) problems.Add(new ServiceProblem(c.Name, c.Service, reason));
        }
        return problems;
    }

    private static string Health(string status) =>
        status.Contains("(unhealthy)", StringComparison.OrdinalIgnoreCase) ? "unhealthy"
        : status.Contains("(healthy)", StringComparison.OrdinalIgnoreCase) ? "healthy"
        : status.Contains("(starting)", StringComparison.OrdinalIgnoreCase) ? "starting" : "";

    /// <summary>Waits until nothing is Created or starting (or nothing changed for <paramref name="idle"/>), then lists what is wrong.</summary>
    public static async Task<IReadOnlyList<ServiceProblem>> WaitAsync(
        ProcessRunner runner, string project, ILogger logger, TimeSpan? timeout = null, TimeSpan? idle = null, CancellationToken cancellationToken = default)
    {
        var wsl = new WslRunner(runner);
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        var idleFor = idle ?? DefaultIdle;
        var lastChange = DateTime.UtcNow;
        var lastStates = string.Empty;
        IReadOnlyList<PodmanContainerInfo> current = [];
        while (true)
        {
            var ps = await wsl.ExecAsync(["-d", CrossposeEnvironment.WslDistro, "--", "podman", "ps", "-a", "--format", "json"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!ps.IsSuccess)
            {
                logger.LogWarning("event=deploy.health.ps_failed exit={Exit} project={Project}", ps.ExitCode, project);
                return [new ServiceProblem(project, project, $"could not list containers (podman ps exit {ps.ExitCode})")];
            }
            current = InProject(PodmanStartGate.ParseContainers(ps.StandardOutput), project);
            var states = string.Join(';', current.Select(c => $"{c.Name}={c.State}/{Health(c.Status)}").Order(StringComparer.Ordinal));
            if (states != lastStates) { lastStates = states; lastChange = DateTime.UtcNow; }
            if (current.Count > 0 && IsSettled(current)) break;
            if (DateTime.UtcNow - lastChange >= idleFor || DateTime.UtcNow >= deadline) break;
            await Task.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }

        if (current.Count == 0) return [new ServiceProblem(project, project, "no containers found for the project")];
        var problems = Problems(current);
        foreach (var p in problems)
            logger.LogWarning("event=deploy.health.service_failed project={Project} service={Service} container={Container} reason={Reason}", project, p.Service, p.Container, p.Reason);
        return problems;
    }
}
