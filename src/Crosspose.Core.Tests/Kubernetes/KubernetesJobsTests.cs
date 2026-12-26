using Crosspose.Core.Kubernetes;

namespace Crosspose.Core.Tests.Kubernetes;

public class KubernetesJobsTests
{
    private const string Jobs = """
        {"items":[
          {"metadata":{"name":"register","uid":"u1","resourceVersion":"9","creationTimestamp":"2026-12-26T10:00:00Z",
                       "annotations":{"meta.helm.sh/release-name":"platform"},
                       "labels":{"app":"register","batch.kubernetes.io/controller-uid":"u1","controller-uid":"u1","job-name":"register"}},
           "spec":{"backoffLimit":3,"selector":{"matchLabels":{"batch.kubernetes.io/controller-uid":"u1"}},
                   "template":{"metadata":{"labels":{"app":"register","batch.kubernetes.io/job-name":"register","controller-uid":"u1"}},
                               "spec":{"containers":[{"name":"r","image":"x"}],"restartPolicy":"Never"}}},
           "status":{"failed":4,"conditions":[{"type":"Failed","status":"True"}]}},
          {"metadata":{"name":"schema","annotations":{"meta.helm.sh/release-name":"platform"}},
           "status":{"succeeded":1,"conditions":[{"type":"Complete","status":"True"}]}},
          {"metadata":{"name":"other","labels":{"app.kubernetes.io/instance":"hello"}},
           "status":{"conditions":[{"type":"Failed","status":"True"}]}},
          {"metadata":{"name":"labelled","labels":{"app.kubernetes.io/instance":"platform"}},
           "status":{"conditions":[{"type":"Failed","status":"True"}]}}
        ]}
        """;

    [Fact]
    public void FailedReleaseJobs_OnlyTheReleasesFailedJobs()
    {
        var names = KubernetesJobs.FailedReleaseJobs(Jobs, "platform").Select(j => (string?)j["metadata"]!["name"]).ToList();
        Assert.Equal(new[] { "register", "labelled" }, names);
        Assert.Empty(KubernetesJobs.FailedReleaseJobs(string.Empty, "platform"));
    }

    [Fact]
    public void Rerunnable_DropsStatusServerFieldsAndControllerLabels()
    {
        var job = KubernetesJobs.Rerunnable(KubernetesJobs.FailedReleaseJobs(Jobs, "platform")[0]);
        var json = job.ToJsonString();
        Assert.Null(job["status"]);
        Assert.Null(job["spec"]!["selector"]);
        Assert.DoesNotContain("u1", json);
        Assert.DoesNotContain("job-name", json);
        Assert.Equal("register", (string?)job["metadata"]!["labels"]!["app"]);
        Assert.Equal("register", (string?)job["spec"]!["template"]!["metadata"]!["labels"]!["app"]);
        Assert.Equal("platform", (string?)job["metadata"]!["annotations"]!["meta.helm.sh/release-name"]);
        Assert.Equal(3, (int?)job["spec"]!["backoffLimit"]);
    }
}
