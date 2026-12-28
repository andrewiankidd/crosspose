using Crosspose.Core.Networking;

namespace Crosspose.Core.Tests.Networking;

public class PortProxyApplicatorTests
{
    private const string Output = """

        Listen on ipv4:             Connect to ipv4:

        Address         Port        Address         Port
        --------------- ----------  --------------- ----------
        172.19.144.1    8089        127.0.0.1       8089
        172.19.144.1    80          127.0.0.1       34212
        172.19.144.1    1433        127.0.0.1       44871
        172.20.192.1    5672        127.0.0.1       41722
        172.19.144.1    9000        10.0.0.5        9000
        """;

    [Fact]
    public void StaleReverseRules_AreWslHostRulesToLoopbackThatNoDeploymentNeeds() =>
        Assert.Equal([(8089, 8089), (80, 34212)], PortProxyApplicator.StaleReverseRules(Output, "172.19.144.1", new HashSet<int> { 1433 }));
}
