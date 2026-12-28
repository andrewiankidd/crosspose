using Crosspose.Core.Configuration;
using Crosspose.Core.Deployment;
using Crosspose.Core.Kubernetes;

namespace Crosspose.Core.Tests.Kubernetes;

public class KubernetesTargetTests
{
    [Theory]
    [InlineData("${PW:-dflt}", null, "dflt")]
    [InlineData("${PW:-dflt}", "", "dflt")]
    [InlineData("${PW-dflt}", "", "")]
    [InlineData("${PW:-dflt}", "set", "set")]
    [InlineData("pw=${PW}", null, "pw=")]
    [InlineData("a $$HOME b", null, "a $HOME b")]
    [InlineData("Data Source=mssql;Password=\"${PW:-P@ss!}\"", null, "Data Source=mssql;Password=\"P@ss!\"")]
    public void Interpolate_ExpandsComposeStyleVariables(string text, string? value, string expected) =>
        Assert.Equal(expected, KubernetesBundle.Interpolate(text, name => name == "PW" ? value : null));

    [Theory]
    [InlineData("Rollout", "rollouts")]
    [InlineData("Policy", "policies")]
    [InlineData("Gateway", "gateways")]
    [InlineData("IngressClass", "ingressclasses")]
    [InlineData("Probe", "probes")]
    public void Kind_PluralMatchesApiServerNaming(string kind, string plural) =>
        Assert.Equal(plural, new KubernetesKind { ApiVersion = "example.io/v1", Kind = kind }.Plural);

    [Fact]
    public void Kind_PlaceholderCrdNamesGroupVersionAndKind()
    {
        var crd = new KubernetesKind { ApiVersion = "external-secrets.io/v1beta1", Kind = "ExternalSecret" }.PlaceholderCrd();
        Assert.Contains("name: externalsecrets.external-secrets.io", crd);
        Assert.Contains("- name: v1beta1", crd);
        Assert.Contains("x-kubernetes-preserve-unknown-fields: true", crd);
    }

    [Fact]
    public void Bundle_RoundTripsThroughItsManifest()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"k8s-bundle-{Guid.NewGuid():N}");
        try
        {
            Assert.False(KubernetesBundle.IsBundle(dir));
            new KubernetesBundle
            {
                Release = "app",
                Chart = "chart/app-1.0.0.tgz",
                Values = ["values/01-values.yaml"],
                HostNames = [new KubernetesHostName { Name = "web.localhost", Service = "web", Ports = [8080] }]
            }.Save(dir);
            Assert.True(KubernetesBundle.IsBundle(dir));
            var loaded = KubernetesBundle.Load(dir);
            Assert.Equal("app", loaded.Release);
            Assert.Equal("default", loaded.Namespace);
            Assert.Equal([8080], Assert.Single(loaded.HostNames).Ports);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ParseTools_ReportsVersionsAndMissingTools()
    {
        var tools = KubernetesTarget.ParseTools("minikube ok v1.39.0\nkubectl missing\nhelm ok v4.3.3+gcd79a89\n");
        Assert.Equal("v1.39.0", tools["minikube"]);
        Assert.Null(tools["kubectl"]);
        Assert.Equal("v4.3.3+gcd79a89", tools["helm"]);
    }

    [Theory]
    [InlineData("Running\n", true)]
    [InlineData("Stopped\n", false)]
    [InlineData("Nonexistent\n", false)]
    public void IsRunning_ReadsHostState(string output, bool running) =>
        Assert.Equal(running, KubernetesTarget.IsRunning(output));

    [Fact]
    public void WithHostNames_RewritesBeforeTheKubernetesPluginAndReplacesEarlierBlocks()
    {
        const string corefile = ".:53 {\n    errors\n    health\n    kubernetes cluster.local in-addr.arpa ip6.arpa {\n       pods insecure\n    }\n    forward . /etc/resolv.conf\n}\n";
        var hosts = new List<KubernetesHostName> { new() { Name = "web.localhost", Service = "web-app" } };
        var once = KubernetesOrchestrator.WithHostNames(corefile, hosts, "default");
        var twice = KubernetesOrchestrator.WithHostNames(once, hosts, "default");

        Assert.Equal(once, twice);
        Assert.Contains("name exact web.localhost web-app.default.svc.cluster.local", once);
        Assert.Contains("answer name web-app.default.svc.cluster.local web.localhost", once);
        Assert.True(once.IndexOf("rewrite stop", StringComparison.Ordinal) < once.IndexOf("kubernetes cluster.local", StringComparison.Ordinal));
    }

    [Fact]
    public void Platforms_KubernetesBundleManifestAddsKubernetesAndLinux()
    {
        Assert.Equal(WorkloadPlatforms.KubernetesPlatforms, WorkloadPlatforms.FromFileNames([KubernetesBundle.ManifestFileName]));
        Assert.Equal(ContainerPlatforms.Linux, WorkloadPlatforms.FromFileNames(["docker-compose.app.linux.yml"]));
        Assert.Equal(ContainerPlatforms.Linux | ContainerPlatforms.Kubernetes, ContainerPlatformSettings.ParseCliValue("kubernetes"));
    }

    [Fact]
    public void NodeLimitsScript_LiftsPidCapsOnTheProfileNode()
    {
        var script = KubernetesTarget.NodeLimitsScript;
        Assert.Contains($"podman update --pids-limit=-1 {KubernetesTarget.Profile}", script);
        Assert.Contains("--format '{{.HostConfig.PidsLimit}}'", script);
        Assert.Contains("DefaultTasksMax=infinity", script);
    }

    [Theory]
    [InlineData("{\"apiVersion\":\"v1\",\"kind\":\"List\",\"items\":[]}", true)]
    [InlineData("{\"apiVersion\":\"v1\",\"kind\":\"List\",\"items\":[{\"kind\":\"Service\"}]}", false)]
    [InlineData("not json", false)]
    public void IsEmptyList_SkipsOnlyListsWithoutItems(string content, bool expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, content);
            Assert.Equal(expected, KubernetesOrchestrator.IsEmptyList(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UrlRewritesTsv_LongestPrefixFirstAndPluginNamed()
    {
        var bundle = new KubernetesBundle
        {
            UrlRewrites =
            {
                new() { From = "https://a.example.com", To = "http://a:80" },
                new() { From = "https://a.example.com.extra", To = "http://b:80" },
                new() { From = "", To = "http://ignored" }
            }
        };
        Assert.Equal("https://a.example.com.extra\thttp://b:80\nhttps://a.example.com\thttp://a:80\n", KubernetesOrchestrator.UrlRewritesTsv(bundle));
        bundle.UrlRewrites.Insert(0, new KubernetesUrlRewrite { From = "http://not-deployed", To = "", Env = { "A_ROOT", "B_ROOT" } });
        Assert.Equal("https://a.example.com.extra\thttp://b:80\nhttps://a.example.com\thttp://a:80\nhttp://not-deployed\t\tA_ROOT,B_ROOT\n", KubernetesOrchestrator.UrlRewritesTsv(bundle));
        Assert.Contains($"name: {KubernetesTarget.UrlRewritePlugin}", KubernetesTarget.UrlRewritePluginScript);
        Assert.Contains("type: postrenderer/v1", KubernetesTarget.UrlRewritePluginScript);
        Assert.Contains("${HELM_PLUGIN_DIR}/rewrite.sh", KubernetesTarget.UrlRewritePluginScript);
    }

    [Fact]
    public void PodsScript_SeparatesEachSourceOnItsOwnLine()
    {
        // The bundle's JSON lists end without a newline; "}---" would hide every later object from kubectl.
        var bundle = new KubernetesBundle { Release = "rel", Cluster = { "cluster/infra.json" }, Persistent = { "cluster/volumes.json" } };
        var script = KubernetesOrchestrator.PodsScript(bundle, Path.GetTempPath());
        Assert.Equal(3, script.Split("echo; echo '---';").Length - 1);
        Assert.DoesNotContain("2>/dev/null; echo '---'", script);
        Assert.Contains(KubernetesOrchestrator.PodsMarker, script);
    }

    [Fact]
    public void RegistryScript_ReadsPodmansPersistentSignInsBeforeDockers()
    {
        var script = KubernetesOrchestrator.RegistryScript("default");
        var persistent = script.IndexOf("$HOME/.config/containers/auth.json", StringComparison.Ordinal);
        Assert.True(persistent > 0);
        Assert.True(persistent < script.IndexOf("$HOME/.docker/config.json", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkloadActionScript_StopKeepsReplicasAndWaitsForPods()
    {
        var bundle = new KubernetesBundle { Release = "rel", Cluster = { "cluster/infra.json" } };
        var script = KubernetesOrchestrator.WorkloadActionScript(bundle, Path.GetTempPath(), Crosspose.Core.Orchestration.ComposeAction.Stop);
        Assert.Contains("helm get manifest 'rel' -n 'default'", script);
        Assert.Contains("rollout\\.argoproj\\.io", script);
        Assert.Contains($"annotate $o {KubernetesOrchestrator.ReplicasAnnotation}=$r --overwrite", script);
        Assert.Contains("scale $o --replicas=0", script);
        Assert.Contains("get pods -l \"$SEL\"", script);
        Assert.Contains("{{range $k, $v := .spec.selector.matchLabels}}", script);
        Assert.EndsWith("[ \"$F\" = 0 ]" + Environment.NewLine, script);
    }

    [Fact]
    public void WorkloadActionScript_StartRestoresSavedReplicas()
    {
        var script = KubernetesOrchestrator.WorkloadActionScript(new KubernetesBundle { Release = "rel" }, Path.GetTempPath(), Crosspose.Core.Orchestration.ComposeAction.Start);
        Assert.Contains($"{{{{index .metadata.annotations \"{KubernetesOrchestrator.ReplicasAnnotation}\"}}}}", script);
        Assert.Contains("scale $o --replicas=$want", script);
        Assert.Contains($"annotate $o {KubernetesOrchestrator.ReplicasAnnotation}-", script);
    }

    [Fact]
    public void ForwardsScript_WaitsUntilEachForwardListens()
    {
        var bundle = new KubernetesBundle { Release = "rel", HostNames = { new KubernetesHostName { Name = "app.localhost", Service = "app", Ports = { 8080 } } } };
        var script = KubernetesOrchestrator.ForwardsScript(bundle);
        var start = script.IndexOf("setsid sh -c", StringComparison.Ordinal);
        var wait = script.IndexOf("until grep -q 'Forwarding from' /var/log/crosspose-forward-rel-app.log", StringComparison.Ordinal);
        Assert.True(start >= 0 && wait > start);
        Assert.Contains("event=kubernetes.forward_not_listening host=app.localhost", script);
    }

    [Fact]
    public void WorkloadActionScript_RestartUsesRestartAtForRollouts()
    {
        var script = KubernetesOrchestrator.WorkloadActionScript(new KubernetesBundle { Release = "rel" }, Path.GetTempPath(), Crosspose.Core.Orchestration.ComposeAction.Restart);
        Assert.Contains("rollout.argoproj.io/*) kubectl -n 'default' patch $o --type merge -p \"{\\\"spec\\\":{\\\"restartAt\\\"", script);
        Assert.Contains("rollout restart $o", script);
    }
}
