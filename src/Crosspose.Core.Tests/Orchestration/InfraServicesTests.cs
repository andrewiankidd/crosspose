using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class InfraServicesTests
{
    private const string Infra = """
        services:
          db:
            image: postgres:16
            labels:
              crosspose.infra: "true"
          cache:
            image: redis
            labels: ["crosspose.infra=true"]
        """;

    private const string App = """
        services:
          web:
            image: web
            labels:
              crosspose.job: "false"
          migrate:
            image: web
        """;

    [Fact]
    public void Parse_FindsLabelledInfraInMapAndListForm()
    {
        var (all, infra) = InfraServices.Parse([Infra, App]);

        Assert.Equal(["db", "cache", "web", "migrate"], all);
        Assert.Equal(new HashSet<string> { "db", "cache" }, infra);
    }

    [Fact]
    public void ServicesToUp_SkipsOnlyRunningInfra()
    {
        var (all, infra) = InfraServices.Parse([Infra, App]);

        Assert.Equal(["cache", "web", "migrate"], InfraServices.ServicesToUp(all, infra, ["db", "web"]));
    }

    [Fact]
    public void ServicesToUp_NullWhenNoInfraIsRunning()
    {
        var (all, infra) = InfraServices.Parse([Infra, App]);

        Assert.Null(InfraServices.ServicesToUp(all, infra, ["web"]));
    }
}
