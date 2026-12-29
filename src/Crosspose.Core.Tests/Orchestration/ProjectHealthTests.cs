using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class ProjectHealthTests
{
    private static PodmanContainerInfo C(string service, string state, string status, int exit = 0, bool job = false, string project = "demo") =>
        new($"{project}-{service}-1", service, state, status, exit, project, job);

    [Fact]
    public void Problems_FlagsServicesThatAreNotRunningAndJobsThatFailed()
    {
        var problems = ProjectHealth.Problems(
        [
            C("api", "running", "Up 5 minutes (healthy)"),
            C("web", "running", "Up 5 minutes"),
            C("migrate", "exited", "Exited (0) 6 minutes ago", 0, job: true),
            C("seed", "exited", "Exited (2) 6 minutes ago", 2, job: true),
            C("queue", "exited", "Exited (0) 16 minutes ago (starting)", 0),
            C("worker", "created", "Created"),
            C("cache", "running", "Up 3 minutes (unhealthy)"),
            C("search", "running", "Up 1 minute (starting)")
        ]);

        Assert.Equal(
            ["cache: unhealthy (demo-cache-1)", "queue: stopped (Exited 0) (demo-queue-1)", "search: still starting (demo-search-1)",
             "seed: job failed (exit 2) (demo-seed-1)", "worker: never started (Created) (demo-worker-1)"],
            problems.Select(p => p.ToString()));
    }

    [Fact]
    public void IsSettled_WaitsOnCreatedAndStartingOnly()
    {
        Assert.True(ProjectHealth.IsSettled([C("a", "running", "Up (healthy)"), C("b", "exited", "Exited (1)", 1)]));
        Assert.False(ProjectHealth.IsSettled([C("a", "running", "Up 10 seconds (starting)")]));
        Assert.False(ProjectHealth.IsSettled([C("a", "created", "Created")]));
    }

    [Fact]
    public void InProject_KeepsTheProjectAndSkipsRecreateTemporaries()
    {
        var kept = ProjectHealth.InProject(
        [
            C("a", "running", "Up"),
            C("b", "running", "Up", project: "other"),
            new PodmanContainerInfo("0123456789ab_demo-a-1", "a", "created", "Created", 0, "demo")
        ], "DEMO");

        Assert.Equal(["demo-a-1"], kept.Select(c => c.Name));
    }
}
