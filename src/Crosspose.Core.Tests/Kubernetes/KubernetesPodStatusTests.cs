using Crosspose.Core.Kubernetes;

namespace Crosspose.Core.Tests.Kubernetes;

public class KubernetesPodStatusTests
{
    private const string Pods = """
        {"items":[
          {"metadata":{"name":"web-7c9-abc","labels":{"app.kubernetes.io/name":"web"}},
           "spec":{"containers":[{"name":"web"},{"name":"proxy"}]},
           "status":{"phase":"Running","startTime":"2026-12-24T18:00:00Z","containerStatuses":[
             {"name":"web","ready":true,"restartCount":1,"state":{"running":{}}},
             {"name":"proxy","ready":false,"restartCount":3,"state":{"waiting":{"reason":"CrashLoopBackOff"}}}]}},
          {"metadata":{"name":"db-schema-1-x2","labels":{"job-name":"db-schema-1"}},
           "spec":{"containers":[{"name":"migrate"}]},
           "status":{"phase":"Succeeded","containerStatuses":[
             {"name":"migrate","ready":false,"restartCount":0,"state":{"terminated":{"reason":"Completed","exitCode":0}}}]}},
          {"metadata":{"name":"cache-0"},"spec":{"containers":[{"name":"cache"}]},"status":{"phase":"Pending"}}
        ]}
        """;

    [Fact]
    public void Parse_SummarisesPodsLikeKubectl()
    {
        var pods = KubernetesPodStatus.Parse(Pods);

        Assert.Equal(["cache-0", "db-schema-1", "web"], pods.Select(p => p.Workload));
        var web = pods.Single(p => p.Workload == "web");
        Assert.Equal(("1/2", "CrashLoopBackOff", 4, false), (web.Ready, web.Status, web.Restarts, web.IsReady));
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.Zero), web.Started);
        var job = pods.Single(p => p.Workload == "db-schema-1");
        Assert.Equal(("Completed", true), (job.Status, job.IsCompleted));
        var pending = pods.Single(p => p.Name == "cache-0");
        Assert.Equal(("0/1", "Pending"), (pending.Ready, pending.Status));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"items\":[]}")]
    public void Parse_EmptyWhenThereAreNoPods(string json) => Assert.Empty(KubernetesPodStatus.Parse(json));
}
