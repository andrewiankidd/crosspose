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
    public void StoppedInProject_LeavesCompletedJobsFinished()
    {
        const string ps = """
            [
              {"Names":["p-schema-1"],"State":"exited","Status":"Exited (0)","ExitCode":0,"Labels":{"com.docker.compose.project":"p","com.docker.compose.service":"schema","crosspose.job":"true"}},
              {"Names":["p-seed-1"],"State":"exited","Status":"Exited (0)","ExitCode":0,"Labels":{"com.docker.compose.project":"p","com.docker.compose.service":"seed"}},
              {"Names":["p-migrate-1"],"State":"exited","Status":"Exited (1)","ExitCode":1,"Labels":{"com.docker.compose.project":"p","com.docker.compose.service":"migrate","crosspose.job":"true"}},
              {"Names":["p-api-1"],"State":"exited","Status":"Exited (137)","ExitCode":137,"Labels":{"com.docker.compose.project":"p","com.docker.compose.service":"api"}}
            ]
            """;
        const string compose = """
            services:
              api:
                depends_on:
                  seed:
                    condition: service_completed_successfully
            """;
        var stopped = PodmanStartGate.StoppedInProject(PodmanStartGate.ParseContainers(ps), "p", PodmanStartGate.ParseDependencies([compose]));
        Assert.Equal(["p-migrate-1", "p-api-1"], stopped.Order(StringComparer.Ordinal).Reverse());
    }

    [Fact]
    public void ParsesDockerComposeProviderLabels()
    {
        var json = """[{"Names":["p-db-1"],"Labels":{"com.docker.compose.service":"db","com.docker.compose.project":"p","crosspose.job":"true"},"State":"exited","Status":"Exited (0)","ExitCode":0}]""";
        var c = Assert.Single(PodmanStartGate.ParseContainers(json));
        Assert.Equal("db", c.Service);
        Assert.Equal("p", c.Project);
        Assert.True(c.IsJob);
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

    [Theory]
    [InlineData("97ebcc0b42e0_platform-erp-api-1", true)]
    [InlineData("platform-erp-api-1", false)]
    [InlineData("deadbeefcafe-x", false)]
    public void IsRecreateTemporary_MatchesComposeReplacementNames(string name, bool expected) =>
        Assert.Equal(expected, PodmanStartGate.IsRecreateTemporary(name));
}
