using Crosspose.Core.Orchestration;
using Xunit;

namespace Crosspose.Core.Tests.Orchestration;

public class PodmanStartGateTests
{
    private const string Compose = """
        services:
          job:
            image: x
          db:
            image: y
          app:
            image: z
            depends_on:
              job:
                condition: service_completed_successfully
              db:
                condition: service_healthy
        """;

    private static PodmanContainerInfo C(string svc, string state, string status = "", int exit = 0) => new($"p_{svc}_1", svc, state, status, exit);

    private static bool Can(params PodmanContainerInfo[] cs) =>
        PodmanStartGate.CanStart("app", PodmanStartGate.ParseDependencies([Compose]), cs);

    [Fact]
    public void WithDependents_AddsServicesThatDependOnTheNamedOnes()
    {
        const string chain = """
            services:
              db:
                image: a
              api:
                image: b
                depends_on: [db]
              register:
                image: c
                depends_on:
                  api:
                    condition: service_healthy
              other:
                image: d
            """;
        var result = PodmanStartGate.WithDependents(["db"], PodmanStartGate.ParseDependencies([chain]));
        Assert.Equal(["db", "api", "register"], result);
    }

    [Fact]
    public void StoppedInProject_OnlyThatProjectsExitedContainers()
    {
        const string ps = """
            [
              {"Names":["p_api_1"],"State":"exited","Status":"Exited (0)","ExitCode":0,"Labels":{"io.podman.compose.project":"p","io.podman.compose.service":"api"}},
              {"Names":["p_db_1"],"State":"running","Status":"Up","ExitCode":0,"Labels":{"io.podman.compose.project":"p","io.podman.compose.service":"db"}},
              {"Names":["q_api_1"],"State":"exited","Status":"Exited (0)","ExitCode":0,"Labels":{"io.podman.compose.project":"q","io.podman.compose.service":"api"}}
            ]
            """;
        Assert.Equal(["p_api_1"], PodmanStartGate.StoppedInProject(PodmanStartGate.ParseContainers(ps), "p"));
    }

    [Fact]
    public void WaitsForJobToComplete() =>
        Assert.False(Can(C("job", "running"), C("db", "running", "Up (healthy)")));

    [Fact]
    public void WaitsForHealthy() =>
        Assert.False(Can(C("job", "exited"), C("db", "running", "Up 5 seconds (starting)")));

    [Fact]
    public void FailedJobBlocksStart() =>
        Assert.False(Can(C("job", "exited", exit: 1), C("db", "running", "Up (healthy)")));

    [Fact]
    public void StartsWhenAllSatisfied() =>
        Assert.True(Can(C("job", "exited"), C("db", "running", "Up 1 minute (healthy)")));

    [Fact]
    public void ServicesWithoutDependenciesStartImmediately() =>
        Assert.True(PodmanStartGate.CanStart("db", PodmanStartGate.ParseDependencies([Compose]), []));

    [Fact]
    public void ParsesPodmanPsJson()
    {
        var json = """[{"Names":["p_db_1"],"Labels":{"io.podman.compose.service":"db"},"State":"running","Status":"Up 4 minutes (healthy)","ExitCode":0}]""";
        var c = Assert.Single(PodmanStartGate.ParseContainers(json));
        Assert.Equal("db", c.Service);
        Assert.Equal("running", c.State);
    }
}
