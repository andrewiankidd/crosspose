using System.Text.Json.Nodes;
using Crosspose.Core.Configuration;
using Crosspose.Core.Kubernetes;
using Crosspose.Dekompose.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Crosspose.Dekompose.Tests.Services;

public class KubernetesBundleWriterTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"k8s-writer-{Guid.NewGuid():N}");

    private const string Manifest = """
        apiVersion: argoproj.io/v1alpha1
        kind: Rollout
        metadata:
          name: web
        spec:
          template:
            metadata:
              labels:
                app: web
                tier: front
                app.kubernetes.io/instance: rendered-as
            spec:
              nodeSelector:
                kubernetes.io/os: linux
                pool: general
              topologySpreadConstraints:
              - maxSkew: 1
                topologyKey: topology.kubernetes.io/zone
                whenUnsatisfiable: DoNotSchedule
              containers:
              - name: app
                image: web:1
                ports:
                - containerPort: 8080
                env:
                - name: DB_PASSWORD
                  valueFrom:
                    secretKeyRef:
                      name: vault
                      key: db-password
                - name: UNKNOWN
                  valueFrom:
                    secretKeyRef:
                      name: vault
                      key: not-in-rules
                volumeMounts:
                - name: cert
                  mountPath: /certs
              volumes:
              - name: cert
                secret:
                  secretName: tls-cert
        ---
        apiVersion: v1
        kind: Service
        metadata:
          name: web
        spec:
          selector:
            app: web
          ports:
          - port: 80
            targetPort: 8080
        ---
        apiVersion: external-secrets.io/v1beta1
        kind: ExternalSecret
        metadata:
          name: vault
        """;

    [Fact]
    public async Task Write_ResolvesSecretsAliasesInfraHostNamesAndCustomKinds()
    {
        var rule = new DekomposeRuleSet
        {
            Match = "*",
            HostNames = { ["web-app"] = "web.localhost" },
            Kubernetes = new DekomposeKubernetes { Controllers = { new DekomposeKubernetesController { Name = "argo-rollouts", Namespace = "argo-rollouts", Manifest = "https://example.test/install.yaml" } }, Infra = { ["db"] = new DekomposeKubernetesInfra { Memory = "1Gi", Cpu = "2" } } },
            Infrastructure =
            {
                new DekomposeInfraDefinition
                {
                    Name = "db", Image = "postgres:16", PortsRaw = { "5432:5432" },
                    Command = "postgres -c 'max_connections=50'",
                    Volumes = { "db_data:/var/lib/postgresql/data", "./init:/docker-entrypoint-initdb.d" },
                    Environment = { ["POSTGRES_PASSWORD"] = "${DB_PW:-local}" },
                    Healthcheck = new Dictionary<string, object?> { ["test"] = new List<object?> { "CMD-SHELL", "pg_isready -U $$USER" }, ["interval"] = "5s", ["retries"] = 4 }
                }
            },
            SecretKeyRefs =
            {
                ["vault"] = new List<DekomposeSecretDefinition>
                {
                    new() { Name = "db-password", Options = { ["value"] = "{{INFRA[DB].ENVIRONMENT[POSTGRES_PASSWORD]}}" } },
                    new() { Name = "tls-cert", Type = "file", Options = { ["filename"] = "tls.pfx", ["value"] = "cert-bytes", ["convert_from_base64"] = "false" } }
                }
            }
        };

        var manifestPath = Path.Combine(_tempDir, "rendered.yaml");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(manifestPath, Manifest);
        var composeDir = Path.Combine(_tempDir, "_compose");
        var generator = new ComposeGenerator(NullLogger<ComposeGenerator>.Instance, _ => true);
        await generator.GenerateAsync(manifestPath, composeDir, "net", true, false, [rule], CancellationToken.None);
        var chart = Path.Combine(_tempDir, "web-1.0.0.tgz");
        File.WriteAllText(chart, "chart");
        var values = Path.Combine(_tempDir, "values.yaml");
        File.WriteAllText(values, "a: 1");

        var bundle = new KubernetesBundleWriter(NullLogger.Instance).Write(new KubernetesBundleInputs(
            manifestPath, composeDir, _tempDir, chart, "web", [values], ["b=2"], [rule], generator.ResolvedSecretKeys, generator.ResolvedSecretFiles));

        Assert.True(KubernetesBundle.IsBundle(_tempDir));
        Assert.Equal("chart/web-1.0.0.tgz", bundle.Chart);
        Assert.Equal(["values/01-values.yaml"], bundle.Values);
        Assert.Equal("argo-rollouts", Assert.Single(bundle.Controllers).Name);
        Assert.Equal(["Rollout", "ExternalSecret"], bundle.Kinds.Select(k => k.Kind));

        var secrets = Items(bundle, "secrets.json");
        var vault = secrets.Single(s => (string?)s["metadata"]!["name"] == "vault");
        Assert.Equal("${DB_PW:-local}", (string?)vault["stringData"]!["db-password"]);
        Assert.Equal("", (string?)vault["stringData"]!["not-in-rules"]);
        var cert = secrets.Single(s => (string?)s["metadata"]!["name"] == "tls-cert");
        Assert.Equal(Convert.ToBase64String("cert-bytes"u8.ToArray()), (string?)cert["data"]!["tls.pfx"]);

        var alias = Assert.Single(Items(bundle, "aliases.json"));
        Assert.Equal("web-app", (string?)alias["metadata"]!["name"]);
        Assert.Equal("front", (string?)alias["spec"]!["selector"]!["tier"]);
        Assert.Equal("web", (string?)alias["spec"]!["selector"]!["app.kubernetes.io/instance"]);
        Assert.Equal(8080, (int)alias["spec"]!["ports"]![0]!["port"]!);

        var infra = Items(bundle, "infra.json");
        var db = infra.Single(i => (string?)i["kind"] == "Deployment")["spec"]!["template"]!["spec"]!["containers"]![0]!;
        Assert.Equal(["postgres", "-c", "max_connections=50"], db["args"]!.AsArray().Select(a => (string)a!));
        Assert.Equal(["sh", "-c", "pg_isready -U $USER"], db["readinessProbe"]!["exec"]!["command"]!.AsArray().Select(a => (string)a!));
        Assert.Equal(4, (int)db["readinessProbe"]!["failureThreshold"]!);
        Assert.Equal(("1Gi", "2", "1Gi"), ((string?)db["resources"]!["limits"]!["memory"], (string?)db["resources"]!["limits"]!["cpu"], (string?)db["resources"]!["requests"]!["memory"]));
        Assert.Contains(infra, i => (string?)i["kind"] == "Service" && (string?)i["metadata"]!["name"] == "db");
        var mount = Assert.Single(db["volumeMounts"]!.AsArray())!;
        Assert.Equal(("db-data", "/var/lib/postgresql/data"), ((string?)mount["name"], (string?)mount["mountPath"]));
        var claimsFile = Assert.Single(bundle.Persistent);
        var claim = Assert.Single(JsonNode.Parse(File.ReadAllText(Path.Combine(_tempDir, KubernetesBundle.Folder, claimsFile)))!["items"]!.AsArray())!;
        Assert.Equal(("PersistentVolumeClaim", "db-data"), ((string?)claim["kind"], (string?)claim["metadata"]!["name"]));
        Assert.DoesNotContain(bundle.Cluster, c => c == claimsFile);

        var infraCompose = File.ReadAllText(Path.Combine(composeDir, "docker-compose.db.infra.yml"));
        Assert.Contains("crosspose.infra: true", infraCompose);
        Assert.Matches(@"(?m)^volumes:\s*\n\s+db_data: \{\}", infraCompose);

        Assert.Equal(new Dictionary<string, string> { ["pool"] = "general", ["topology.kubernetes.io/zone"] = "crosspose" }, bundle.NodeLabels);

        var host = Assert.Single(bundle.HostNames);
        Assert.Equal(("web.localhost", "web-app"), (host.Name, host.Service));
        Assert.Equal([8080], host.Ports);
    }

    [Fact]
    public async Task Write_RewritesLocalServiceUrlsThroughVirtualServicesAndServices()
    {
        const string manifest = """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: worker
            spec:
              template:
                spec:
                  containers:
                  - name: worker
                    image: worker:1
                    env:
                    - name: API_ROOT
                      value: https://local-test-svc-webapp.example.com/api/
                    - name: CORE_ROOT
                      value: https://local-test-svc-core.example.com
                    - name: GONE_ROOT
                      value: https://local-test-svc-gone.example.com
                    - name: MAIL_ROOT
                      value: http://mail.default.svc.cluster.local:80
                    - name: CORE_INTERNAL
                      value: http://core.default.svc.cluster.local:8080
            ---
            apiVersion: v1
            kind: Service
            metadata:
              name: core
            spec:
              ports:
              - port: 8080
            ---
            apiVersion: v1
            kind: Service
            metadata:
              name: api
            spec:
              ports:
              - port: 80
            ---
            apiVersion: networking.istio.io/v1
            kind: VirtualService
            metadata:
              name: api-ingress
            spec:
              hosts:
              - local-test-svc-webapp.example.com
              http:
              - route:
                - destination:
                    host: api.default.svc.cluster.local
            """;
        var rule = new DekomposeRuleSet
        {
            Match = "*",
            LocalServiceMatch = { "local-*.example.com" },
            UrlOverrides = { new DekomposeUrlOverride { From = "http://not-deployed", To = "", Env = { "GONE_ROOT", "MAIL_ROOT" } } }
        };
        var manifestPath = Path.Combine(_tempDir, "rendered.yaml");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(manifestPath, manifest);
        var composeDir = Path.Combine(_tempDir, "_compose");
        var generator = new ComposeGenerator(NullLogger<ComposeGenerator>.Instance, _ => true);
        await generator.GenerateAsync(manifestPath, composeDir, "net", false, false, [rule], CancellationToken.None);
        var chart = Path.Combine(_tempDir, "worker-1.0.0.tgz");
        File.WriteAllText(chart, "chart");

        var bundle = new KubernetesBundleWriter(NullLogger.Instance).Write(new KubernetesBundleInputs(
            manifestPath, composeDir, _tempDir, chart, "worker", [], [], [rule], generator.ResolvedSecretKeys, generator.ResolvedSecretFiles));

        Assert.Equal(
            [
                ("https://local-test-svc-webapp.example.com", "http://api:80", ""),
                ("http://mail.default.svc.cluster.local:80", "http://not-deployed", ""),
                ("https://local-test-svc-core.example.com", "http://core:8080", ""),
                ("https://local-test-svc-gone.example.com", "http://not-deployed", ""),
                ("http://not-deployed", "", "GONE_ROOT,MAIL_ROOT")
            ],
            bundle.UrlRewrites.Select(r => (r.From, r.To, string.Join(',', r.Env))));
        var loaded = KubernetesBundle.Load(_tempDir).UrlRewrites;
        Assert.Equal(bundle.UrlRewrites.Count, loaded.Count);
        Assert.Equal(["GONE_ROOT", "MAIL_ROOT"], loaded[^1].Env);
    }

    private List<JsonNode> Items(KubernetesBundle bundle, string file)
    {
        var path = Path.Combine(_tempDir, KubernetesBundle.Folder, bundle.Cluster.Single(c => c.EndsWith(file)));
        return JsonNode.Parse(File.ReadAllText(path))!["items"]!.AsArray().Select(i => i!).ToList();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }
}
