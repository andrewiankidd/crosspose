using Crosspose.Core.Orchestration;
using Xunit;

namespace Crosspose.Core.Tests.Orchestration;

public class ComposeEndpointsTests
{
    [Fact]
    public void ListsPublishedPortsPerService()
    {
        var yaml = """
            services:
              web:
                ports:
                - 37426:8080
              mssql:
                ports:
                - "127.0.0.1:48101:1433/tcp"
              worker:
                image: x
            """;

        var endpoints = ComposeEndpoints.Describe([yaml]);

        Assert.Equal(2, endpoints.Count);
        Assert.Contains(new ComposeEndpoint("web", 37426, 8080), endpoints);
        Assert.Contains(new ComposeEndpoint("mssql", 48101, 1433), endpoints);
    }
}
