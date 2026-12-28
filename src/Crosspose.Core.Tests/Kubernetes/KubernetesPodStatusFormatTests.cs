using Crosspose.Core.Kubernetes;

namespace Crosspose.Core.Tests.Kubernetes;

public class KubernetesPodStatusFormatTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FormatTable_AlignsColumnsAndShowsAge()
    {
        var pods = new[]
        {
            new KubernetesPodStatus("web-api-abc", "web-api", "Running", "Running", 1, 1, 2, Now.AddHours(-41).AddMinutes(-5)),
            new KubernetesPodStatus("mssql-x", "mssql", "Running", "Running", 1, 1, 0, Now.AddMinutes(-3)),
        };
        var lines = KubernetesPodStatus.FormatTable(pods, Now).Split(Environment.NewLine);
        Assert.StartsWith("WORKLOAD", lines[0]);
        Assert.Equal(lines[0].IndexOf("POD", StringComparison.Ordinal), lines[1].IndexOf("web-api-abc", StringComparison.Ordinal));
        Assert.EndsWith("1d17h", lines[1]);
        Assert.EndsWith("3m", lines[2]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("web-api", true)]
    [InlineData("WEB-API-ab", true)]
    [InlineData("mssql", false)]
    public void MatchesWorkload_ByWorkloadOrPodPrefix(string? workload, bool expected) =>
        Assert.Equal(expected, new KubernetesPodStatus("web-api-abc", "web-api", "Running", "Running", 1, 1, 0, null).MatchesWorkload(workload));
}
