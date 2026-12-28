using Crosspose.Core.Orchestration;
using Xunit;

namespace Crosspose.Core.Tests.Orchestration;

public class HostPortHoldersTests
{
    private static ContainerProcessInfo C(string platform, string name, string ports, string? project, string state = "running") =>
        new(platform, name, name, "img", "Up", state, ports, project, "linux");

    [Fact]
    public void ReadsDockerAndPodmanPortText()
    {
        Assert.Equal([80, 8443], HostPortHolders.PublishedPorts("0.0.0.0:80->80/tcp, [::]:8443->443/tcp"));
        Assert.Equal([80, 1433], HostPortHolders.PublishedPorts("80:8080, 1433:1433, *:9000"));
        Assert.Empty(HostPortHolders.PublishedPorts(null));
    }

    [Fact]
    public void NamesOtherProjectsContainersButNotOwn()
    {
        var wanted = new[] { new ComposeEndpoint("web", 80, 8080), new ComposeEndpoint("db", 1433, 1433) };
        var running = new[]
        {
            C("podman", "review-nginx-1", "80:80", "review-stack"),
            C("podman", "platform-db-1", "1433:1433", "platform"),
            C("podman", "old-web-1", "80:80", "old", state: "exited")
        };

        var holders = HostPortHolders.FromContainers(wanted, running, "platform");

        var h = Assert.Single(holders);
        Assert.Equal(80, h.Port);
        Assert.Equal("web", h.Service);
        Assert.Contains("review-nginx-1", h.Holder);
        Assert.Contains("review-stack", h.Holder);
        Assert.Equal([1433], HostPortHolders.OwnPorts(running, "platform"));
    }

    [Fact]
    public void ParsesNetstatAndTasklist()
    {
        var netstat = "\r\nActive Connections\r\n\r\n  Proto  Local Address          Foreign Address        State           PID\r\n  TCP    0.0.0.0:80             0.0.0.0:0              LISTENING       4321\r\n  TCP    127.0.0.1:5000         127.0.0.1:61000        ESTABLISHED     99\r\n";
        Assert.Equal(new Dictionary<int, int> { [80] = 4321 }, HostPortHolders.ParseNetstat(netstat));
        Assert.Equal("nginx.exe", HostPortHolders.ParseTasklistName("\"nginx.exe\",\"4321\",\"Console\",\"1\",\"12,345 K\"\r\n"));
        Assert.Null(HostPortHolders.ParseTasklistName("INFO: No tasks are running which match the specified criteria."));
    }
}
