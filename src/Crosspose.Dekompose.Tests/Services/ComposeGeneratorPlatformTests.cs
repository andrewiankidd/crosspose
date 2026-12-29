using Crosspose.Core.Configuration;
using Crosspose.Dekompose.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Crosspose.Dekompose.Tests.Services;

public class ComposeGeneratorPlatformTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "crosspose-tests", Guid.NewGuid().ToString("N"));

    public ComposeGeneratorPlatformTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static string Workload(string name, string os, int port) => $"""
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: {name}
        spec:
          selector:
            matchLabels:
              app: {name}
          template:
            metadata:
              labels:
                app: {name}
            spec:
              nodeSelector:
                kubernetes.io/os: {os}
              containers:
              - name: {name}
                image: {name}:latest
                ports:
                - containerPort: {port}
        ---
        apiVersion: v1
        kind: Service
        metadata:
          name: {name}
        spec:
          selector:
            app: {name}
          ports:
          - port: {port}
            targetPort: {port}
        """;

    private bool _resourceLimits;

    private async Task<(ConversionSummary Summary, string Report)> Run(params string[] workloadYaml)
    {
        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, string.Join("\n---\n", workloadYaml));
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(outDir);

        var generator = new ComposeGenerator(NullLogger<ComposeGenerator>.Instance) { CarryResourceLimits = _resourceLimits };
        var summary = await generator.GenerateAsync(manifest, outDir, "test-net", false, true, Array.Empty<DekomposeRuleSet>(), CancellationToken.None);

        return (summary, File.ReadAllText(Path.Combine(outDir, "conversion-report.yaml")));
    }

    [Fact]
    public async Task LinuxOnlyChart_RegistersNoPortProxyRequirements()
    {
        var (_, report) = await Run(Workload("worker", "linux", 8080), Workload("api", "linux", 5000));

        Assert.DoesNotContain("portProxyRequirements", report);
        Assert.DoesNotContain("reversePortProxyRequirements", report);
    }

    [Fact]
    public async Task MixedChart_StillRegistersForwardProxyForLinuxService()
    {
        var (_, report) = await Run(Workload("frontend", "windows", 443), Workload("backend", "linux", 5000));

        Assert.Contains("portProxyRequirements", report);
    }

    [Fact]
    public async Task MixedChart_ProxiesEachLinuxServiceOnItsHostPort()
    {
        var (_, report) = await Run(Workload("frontend", "windows", 443), Workload("core", "linux", 8080), Workload("ui", "linux", 8080));

        foreach (var svc in new[] { "core", "ui" })
        {
            var compose = string.Concat(Directory.GetFiles(Path.Combine(_tempDir, "out"), $"docker-compose.{svc}.*.yml").Select(File.ReadAllText));
            var hostPort = System.Text.RegularExpressions.Regex.Match(compose, @"(\d+):8080").Groups[1].Value;
            Assert.Matches($@"port: {hostPort}\s+connectPort: {hostPort}", report);
        }
    }

    [Fact]
    public async Task InfraVariants_ForwardProxyTargetsTheLinuxVariant()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("winapp", "windows") + "\n---\n" + AppWithSqlEnv("linapp", "linux"), MssqlBothOs());

        var linux = File.ReadAllText(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml").Single());
        var linuxPort = System.Text.RegularExpressions.Regex.Match(linux, @"(\d+):1433").Groups[1].Value;
        var report = File.ReadAllText(Path.Combine(outDir, "conversion-report.yaml"));
        Assert.Matches($@"port: 1433\s+connectPort: {linuxPort}\s", report);
    }

    [Fact]
    public async Task SharedInfra_MixedRenderKeepsOnlyTheOwnerInstance()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("winapp", "windows") + "\n---\n" + AppWithSqlEnv("linapp", "linux"), MssqlBothOs("linux"));

        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
        Assert.Empty(Directory.GetFiles(outDir, "docker-compose.mssql.windows.yml"));
        var win = string.Concat(Directory.GetFiles(outDir, "docker-compose.winapp.windows.yml").Select(File.ReadAllText));
        Assert.Contains("Data Source=${NAT_GATEWAY_IP};", win);
        var lin = string.Concat(Directory.GetFiles(outDir, "docker-compose.linapp.linux.yml").Select(File.ReadAllText));
        Assert.Contains("Data Source=mssql;", lin);
        var linuxPort = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(outDir, "docker-compose.mssql.linux.yml")), @"(\d+):1433").Groups[1].Value;
        Assert.Matches($@"port: 1433\s+connectPort: {linuxPort}\s", File.ReadAllText(Path.Combine(outDir, "conversion-report.yaml")));
    }

    [Fact]
    public async Task SharedInfra_BareNameFromWindowsGoesThroughTheGateway()
    {
        var yaml = AppWithSqlEnv("winapp", "windows").Replace("{{INFRA[MSSQL].HOSTNAME}}", "mssql,1433") + "\n---\n" + AppWithSqlEnv("linapp", "linux");
        var outDir = Path.Combine(_tempDir, "out");
        File.WriteAllText(Path.Combine(_tempDir, "manifest.yaml"), yaml);
        Directory.CreateDirectory(outDir);
        await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance)
            .GenerateAsync(Path.Combine(_tempDir, "manifest.yaml"), outDir, "test-net", true, true, [MssqlBothOs("linux")], CancellationToken.None);

        var win = File.ReadAllText(Directory.GetFiles(outDir, "docker-compose.winapp.windows.yml").Single());
        Assert.Contains("Data Source=${NAT_GATEWAY_IP},1433;", win);
    }

    [Fact]
    public async Task SharedInfra_WindowsOwnerIsReachedFromLinuxThroughTheReverseProxy()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("winapp", "windows") + "\n---\n" + AppWithSqlEnv("linapp", "linux"), MssqlBothOs("windows"));

        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.windows.yml"));
        Assert.Empty(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
        var win = File.ReadAllText(Directory.GetFiles(outDir, "docker-compose.winapp.windows.yml").Single());
        Assert.Contains("Data Source=mssql;", win);
        var lin = File.ReadAllText(Directory.GetFiles(outDir, "docker-compose.linapp.linux.yml").Single());
        Assert.DoesNotContain("Data Source=mssql;", lin);
        Assert.Contains("reversePortProxyRequirements", File.ReadAllText(Path.Combine(outDir, "conversion-report.yaml")));
    }

    [Fact]
    public async Task SharedInfra_SingleOsRenderStillUsesItsOwnInstance()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("app", "windows"), MssqlBothOs("linux"));

        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.windows.yml"));
        Assert.Empty(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
    }

    [Fact]
    public async Task SharedInfra_UnknownOwnerKeepsBothInstances()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("winapp", "windows") + "\n---\n" + AppWithSqlEnv("linapp", "linux"), MssqlBothOs("macos"));

        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.windows.yml"));
        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
    }

    [Fact]
    public async Task Summary_ListsWindowsWorkloads()
    {
        var (summary, _) = await Run(Workload("frontend", "windows", 443), Workload("backend", "linux", 5000));

        Assert.Single(summary.WindowsServices);
        Assert.Contains("frontend", summary.WindowsServices[0]);
        Assert.Contains(summary.LinuxServices, n => n.Contains("backend"));
    }

    [Fact]
    public async Task Summary_LinuxOnlyChartHasNoWindowsServices()
    {
        var (summary, _) = await Run(Workload("backend", "linux", 5000));

        Assert.Empty(summary.WindowsServices);
    }

    private static string AppWithSqlEnv(string name, string os) => $$"""
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: {{name}}
        spec:
          selector:
            matchLabels:
              app: {{name}}
          template:
            metadata:
              labels:
                app: {{name}}
            spec:
              nodeSelector:
                kubernetes.io/os: {{os}}
              containers:
              - name: {{name}}
                image: {{name}}:latest
                env:
                - name: DB
                  value: "Data Source=@@HOST@@;Initial Catalog=x"
                ports:
                - containerPort: 8080
        """.Replace("@@HOST@@", "{{INFRA[MSSQL].HOSTNAME}}");

    private static DekomposeRuleSet MssqlLinux() => new()
    {
        Match = "*",
        Infrastructure = { new DekomposeInfraDefinition { Name = "mssql", Image = "mssql:test", Os = "linux", PortsRaw = { "1433:1433" } } }
    };

    private async Task<string> RunWithRules(string workloadYaml, params DekomposeRuleSet[] rules)
    {
        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, workloadYaml);
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(outDir);

        await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance)
            .GenerateAsync(manifest, outDir, "test-net", true, false, rules, CancellationToken.None);
        return outDir;
    }

    private static DekomposeInfraDefinition Mssql(string os, string image) =>
        new() { Name = "mssql", Image = image, Os = os, PortsRaw = { "1433:1433" } };

    private static DekomposeRuleSet MssqlBothOs() => new()
    {
        Match = "*",
        Infrastructure = { Mssql("linux", "mssql:linux"), Mssql("windows", "mssql:windows") }
    };

    private static DekomposeRuleSet MssqlBothOs(string sharedOwner)
    {
        var rules = MssqlBothOs();
        rules.SharedInfra["mssql"] = sharedOwner;
        return rules;
    }

    private static string AppWithSchemaJob(string os) => $$"""
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: app
        spec:
          selector:
            matchLabels:
              app: app
          template:
            metadata:
              labels:
                app: app
            spec:
              nodeSelector:
                kubernetes.io/os: {{os}}
              containers:
              - name: app
                image: app:latest
        ---
        apiVersion: batch/v1
        kind: Job
        metadata:
          name: app-db-schema
        spec:
          template:
            spec:
              nodeSelector:
                kubernetes.io/os: {{os}}
              containers:
              - name: schema
                image: schema:latest
        """;

    [Fact]
    public async Task SchemaJob_OnWindows_AppWaitsForItToComplete()
    {
        var outDir = await RunWithRules(AppWithSchemaJob("windows"));
        var compose = string.Concat(Directory.GetFiles(outDir, "docker-compose.*.windows.yml").Select(File.ReadAllText));
        Assert.Contains("service_completed_successfully", compose);
    }

    [Fact]
    public async Task SchemaJob_OnLinux_AppWaitsForItToComplete()
    {
        var outDir = await RunWithRules(AppWithSchemaJob("linux"));
        var compose = string.Concat(Directory.GetFiles(outDir, "docker-compose.*.linux.yml").Select(File.ReadAllText));
        Assert.Contains("service_completed_successfully", compose);
    }

    private static string WaveJob(string name, int wave) => $$"""
        apiVersion: batch/v1
        kind: Job
        metadata:
          name: {{name}}
          annotations:
            argocd.argoproj.io/sync-wave: "{{wave}}"
        spec:
          template:
            spec:
              nodeSelector:
                kubernetes.io/os: linux
              containers:
              - name: {{name}}
                image: {{name}}:latest
        """;

    private static string ApiWithProbe() => """
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: api
        spec:
          selector:
            matchLabels:
              app: api
          template:
            metadata:
              labels:
                app: api
            spec:
              nodeSelector:
                kubernetes.io/os: linux
              containers:
              - name: api
                image: api:latest
                readinessProbe:
                  httpGet:
                    path: /live
                    port: 80
        """;

    private static Dictionary<object, object?> ServiceDef(string outDir, string service)
    {
        var deserializer = new YamlDotNet.Serialization.DeserializerBuilder().Build();
        var seen = new List<string>();
        foreach (var file in Directory.GetFiles(outDir, "docker-compose.*.yml"))
        {
            var root = deserializer.Deserialize<Dictionary<object, object?>>(File.ReadAllText(file));
            if (root?["services"] is Dictionary<object, object?> services && services.TryGetValue(service, out var def))
                return (Dictionary<object, object?>)def!;
            if (root?["services"] is Dictionary<object, object?> all) seen.AddRange(all.Keys.Select(k => k.ToString()!));
        }
        throw new Xunit.Sdk.XunitException($"service {service} not found in {string.Join(",", seen)}");
    }

    private static Dictionary<object, object?> DependsOn(string outDir, string service) =>
        ServiceDef(outDir, service).TryGetValue("depends_on", out var d) && d is Dictionary<object, object?> map ? map : new();

    [Fact]
    public async Task StartupProbe_BecomesHealthcheckStartPeriod()
    {
        var manifest = ApiWithProbe().Replace("\r\n", "\n").Replace("            port: 80", "            port: 80\n          initialDelaySeconds: 10\n        startupProbe:\n          httpGet:\n            path: /ready\n            port: 80\n          failureThreshold: 60\n          periodSeconds: 10\n");
        var outDir = await RunWithRules(manifest);
        var health = Assert.IsType<Dictionary<object, object?>>(ServiceDef(outDir, "api-api")["healthcheck"]);
        Assert.Equal("600s", health["start_period"]);
    }

    [Fact]
    public async Task NoStartupProbe_KeepsInitialDelayAsStartPeriod()
    {
        var manifest = ApiWithProbe().Replace("\r\n", "\n").Replace("            port: 80", "            port: 80\n          initialDelaySeconds: 10\n");
        var outDir = await RunWithRules(manifest);
        var health = Assert.IsType<Dictionary<object, object?>>(ServiceDef(outDir, "api-api")["healthcheck"]);
        Assert.Equal("10s", health["start_period"]);
    }

    [Fact]
    public async Task SyncWave_LaterJobWaitsForEarlierWorkloadsHealthy_AcrossFiles()
    {
        var outDir = await RunWithRules(string.Join("\n---\n", ApiWithProbe(), WaveJob("api-db-schema", -5), WaveJob("register", 10)));
        var deps = DependsOn(outDir, "register-register");
        var api = Assert.IsType<Dictionary<object, object?>>(deps["api-api"]);
        Assert.Equal("service_healthy", api["condition"]);
        Assert.Equal("service_completed_successfully", ((Dictionary<object, object?>)deps["api-db-schema"]!)["condition"]);
        Assert.False(DependsOn(outDir, "api-db-schema").ContainsKey("register-register"));
    }

    [Fact]
    public async Task SyncWave_WorkloadDoesNotWaitForLaterWaveJobInItsOwnFile()
    {
        var outDir = await RunWithRules(string.Join("\n---\n", ApiWithProbe(), WaveJob("api-db-schema", -5), WaveJob("api-register", 10)));
        var apiDeps = DependsOn(outDir, "api-api");
        Assert.True(apiDeps.ContainsKey("api-db-schema"));
        Assert.False(apiDeps.ContainsKey("api-register"));
        Assert.Equal("service_healthy", ((Dictionary<object, object?>)DependsOn(outDir, "api-register")["api-api"]!)["condition"]);
    }

    [Fact]
    public async Task SyncWave_Absent_KeepsJobsBeforeWorkloads()
    {
        var outDir = await RunWithRules(AppWithSchemaJob("linux"));
        Assert.True(DependsOn(outDir, "app-app").ContainsKey("app-schema"));
        Assert.Empty(DependsOn(outDir, "app-schema"));
    }

    [Fact]
    public async Task InitContainer_AppWaitsForItToComplete()
    {
        var manifest = AppWithSchemaJob("linux").Replace("\r\n", "\n").Replace("      containers:\n      - name: app", "      initContainers:\n      - name: seed\n        image: seed:latest\n      containers:\n      - name: app");
        var outDir = await RunWithRules(manifest);
        var compose = string.Concat(Directory.GetFiles(outDir, "docker-compose.*.linux.yml").Select(File.ReadAllText));
        Assert.Matches(@"seed:\s*\r?\n\s*condition: service_completed_successfully", compose);
    }

    [Fact]
    public async Task Container_CommandAndArgs_BecomeEntrypointAndCommand()
    {
        var manifest = AppWithSchemaJob("windows").Replace("\r\n", "\n").Replace("      - name: app\n        image: app:latest", "      - name: app\n        image: app:latest\n        command:\n        - powershell\n        args:\n        - -Command\n        - Write-Host ready");
        var outDir = await RunWithRules(manifest);
        var compose = string.Concat(Directory.GetFiles(outDir, "docker-compose.*.windows.yml").Select(File.ReadAllText));
        Assert.Matches(@"entrypoint:\s*\r?\n\s*- powershell", compose);
        Assert.Matches(@"command:\s*\r?\n\s*- -Command\s*\r?\n\s*- Write-Host ready", compose);
    }

    [Fact]
    public async Task InitContainer_WindowsRunAsUserName_BecomesComposeUser()
    {
        var manifest = AppWithSchemaJob("windows").Replace("\r\n", "\n").Replace("      containers:\n      - name: app", "      initContainers:\n      - name: seed\n        image: seed:latest\n        securityContext:\n          windowsOptions:\n            runAsUserName: ContainerAdministrator\n      containers:\n      - name: app");
        var outDir = await RunWithRules(manifest);
        var compose = string.Concat(Directory.GetFiles(outDir, "docker-compose.*.windows.yml").Select(File.ReadAllText));
        Assert.Contains("user: ContainerAdministrator", compose);
    }

    [Fact]
    public async Task HostPorts_SkipPortsTheMachineCannotBind()
    {
        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, AppWithSqlEnv("app", "linux"));
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(outDir);

        await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance, port => port % 2 == 0)
            .GenerateAsync(manifest, outDir, "test-net", true, false, [MssqlBothOs()], CancellationToken.None);

        var ports = Directory.GetFiles(outDir, "docker-compose.*.yml")
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"- (\d+):\d+").Select(m => int.Parse(m.Groups[1].Value)))
            .ToList();
        Assert.NotEmpty(ports);
        Assert.All(ports, port => Assert.Equal(0, port % 2));
    }

    [Fact]
    public async Task HostPorts_SameManifestGivesSamePortsEachRun()
    {
        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, AppWithSqlEnv("app", "linux"));

        async Task<string> PortsOf(string name)
        {
            var outDir = Path.Combine(_tempDir, name);
            Directory.CreateDirectory(outDir);
            await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance, _ => true)
                .GenerateAsync(manifest, outDir, "test-net", true, true, [MssqlBothOs()], CancellationToken.None);
            return string.Join(",", Directory.GetFiles(outDir, "docker-compose.*.yml").OrderBy(Path.GetFileName)
                .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"- (\d+):\d+").Select(m => m.Groups[1].Value)));
        }

        var first = await PortsOf("one");
        Assert.NotEmpty(first);
        Assert.Equal(first, await PortsOf("two"));
    }

    [Fact]
    public async Task HostPorts_ReusedWhileThePreviousStackStillHoldsThem()
    {
        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, AppWithSqlEnv("app", "linux"));
        var held = new HashSet<int>();

        async Task<string> PortsOf(string name)
        {
            var outDir = Path.Combine(_tempDir, "outputs", name);
            Directory.CreateDirectory(outDir);
            await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance, port => !held.Contains(port))
                .GenerateAsync(manifest, outDir, "test-net", true, true, [MssqlBothOs()], CancellationToken.None);
            var ports = Directory.GetFiles(outDir, "docker-compose.*.yml").OrderBy(Path.GetFileName)
                .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"- (\d+):\d+").Select(m => int.Parse(m.Groups[1].Value)))
                .ToList();
            foreach (var port in ports) held.Add(port);
            // --compress keeps only the zip of an earlier output.
            System.IO.Compression.ZipFile.CreateFromDirectory(outDir, outDir + ".zip");
            Directory.Delete(outDir, recursive: true);
            return string.Join(",", ports);
        }

        var first = await PortsOf("chart");
        Assert.NotEmpty(first);
        Assert.Equal(first, await PortsOf("chart-1"));
    }

    [Fact]
    public async Task InfraVariants_WindowsWorkloadUsesWindowsVariant()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("app", "windows"), MssqlBothOs());

        var winInfra = Directory.GetFiles(outDir, "docker-compose.mssql.windows.yml");
        Assert.Single(winInfra);
        Assert.Contains("mssql:windows", File.ReadAllText(winInfra[0]));
        Assert.Empty(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
        var app = string.Concat(Directory.GetFiles(outDir, "docker-compose.app.*.yml").Select(File.ReadAllText));
        Assert.Contains("Data Source=mssql;", app);
        Assert.Contains("depends_on", app);
    }

    [Fact]
    public async Task InfraVariants_LinuxWorkloadUsesLinuxVariant()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("app", "linux"), MssqlBothOs());

        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
        Assert.Empty(Directory.GetFiles(outDir, "docker-compose.mssql.windows.yml"));
    }

    [Fact]
    public async Task InfraVariants_MixedWorkloadsGetBothVariants()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("winapp", "windows") + "\n---\n" + AppWithSqlEnv("linapp", "linux"), MssqlBothOs());

        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.windows.yml"));
        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
    }

    [Fact]
    public async Task SingleInfraDefinition_StillServesBothOsViaGateway()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("app", "windows"), MssqlLinux());

        Assert.Single(Directory.GetFiles(outDir, "docker-compose.mssql.linux.yml"));
        var app = string.Concat(Directory.GetFiles(outDir, "docker-compose.app.*.yml").Select(File.ReadAllText));
        Assert.Contains("NAT_GATEWAY_IP", app);
    }

    [Fact]
    public async Task WindowsLoopbackEnv_IsRewrittenToTheNatGatewayUnlessTheRuleKeepsIt()
    {
        var yaml = AppWithSqlEnv("app", "windows").Replace("        ports:", "        - name: FEATURE_FLAG_ACCESS_KEY\n          value: localhost\n        ports:");

        var rewritten = string.Concat(Directory.GetFiles(await RunWithRules(yaml, MssqlLinux()), "docker-compose.app.*.yml").Select(File.ReadAllText));
        Assert.DoesNotContain("FEATURE_FLAG_ACCESS_KEY: localhost", rewritten);

        Directory.Delete(Path.Combine(_tempDir, "out"), recursive: true);
        var keep = MssqlLinux();
        keep.KeepLoopbackEnv.Add("FEATURE_FLAG_ACCESS_KEY");
        var kept = string.Concat(Directory.GetFiles(await RunWithRules(yaml, keep), "docker-compose.app.*.yml").Select(File.ReadAllText));
        Assert.Contains("FEATURE_FLAG_ACCESS_KEY: \"localhost\"", kept);
        Assert.Contains("NAT_GATEWAY_IP", kept);
    }

    [Fact]
    public async Task UrlOverride_WithEnvNames_AppliesOnlyToThoseVariables()
    {
        var yaml = AppWithSqlEnv("app", "linux").Replace("        ports:", "        - name: GONE_ROOT\n          value: http://gone.default.svc.cluster.local\n        - name: GONE_REQUIRED\n          value: http://gone.default.svc.cluster.local\n        ports:");
        var rule = new DekomposeRuleSet { Match = "*", UrlOverrides = { new DekomposeUrlOverride { From = "http://not-deployed", To = "", Env = { " gone_root ", "" } } } };

        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, yaml);
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(outDir);
        await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance)
            .GenerateAsync(manifest, outDir, "test-net", true, true, new[] { rule }, CancellationToken.None);

        var app = string.Concat(Directory.GetFiles(outDir, "docker-compose.app.*.yml").Select(File.ReadAllText));
        Assert.Contains("GONE_ROOT: \"\"", app);
        Assert.Contains("GONE_REQUIRED: \"http://not-deployed\"", app);
    }

    [Fact]
    public async Task NetworkAliases_AreEmittedOnTheServicesNetworkOnly()
    {
        var rule = new DekomposeRuleSet { Match = "*", NetworkAliases = { ["api-api"] = new List<string> { "api.localhost", " api.localhost ", "" } } };

        var outDir = await RunWithRules(Workload("api", "linux", 80) + "\n---\n" + Workload("worker", "linux", 8080), rule);

        var api = File.ReadAllText(Path.Combine(outDir, "docker-compose.api.linux.yml")).Replace("\r\n", "\n");
        Assert.Contains("networks:\n      test-net:\n        aliases:\n        - api.localhost\n", api);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(api, "api\\.localhost"));
        var worker = File.ReadAllText(Path.Combine(outDir, "docker-compose.worker.linux.yml"));
        Assert.DoesNotContain("aliases", worker);
    }

    [Fact]
    public async Task HostNames_PublishTheContainerPortAndAreUsedInSameOsUrls()
    {
        const string web = """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: web
            spec:
              template:
                spec:
                  nodeSelector:
                    kubernetes.io/os: linux
                  containers:
                  - name: web
                    image: web:latest
                    env:
                    - name: API_ROOT
                      value: https://local-dev-svc-api.example.com/sign-in
                    ports:
                    - containerPort: 80
            """;
        var rule = new DekomposeRuleSet { Match = "*", LocalServiceMatch = { "local-*.example.com" }, HostNames = { ["api-api"] = "api.localhost" } };
        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, Workload("api", "linux", 8080) + "\n---\n" + web);
        var outDir = Path.Combine(_tempDir, "out");

        await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance, _ => true)
            .GenerateAsync(manifest, outDir, "test-net", true, true, new[] { rule }, CancellationToken.None);

        var api = File.ReadAllText(Path.Combine(outDir, "docker-compose.api.linux.yml")).Replace("\r\n", "\n");
        Assert.Contains("- 8080:8080", api);
        Assert.Contains("aliases:\n        - api.localhost\n", api);
        var webYaml = File.ReadAllText(Path.Combine(outDir, "docker-compose.web.linux.yml"));
        Assert.Contains("http://api.localhost:8080/sign-in", webYaml);
        Assert.DoesNotContain("- 80:80", webYaml);
    }

    [Fact]
    public async Task HostNames_WithAPort_PublishOnlyThatPortOnTheSameHostPort()
    {
        var rule = new DekomposeRuleSet { Match = "*", HostNames = { ["api-api"] = "api.localhost:8089" } };

        var outDir = await RunWithRules(Workload("api", "windows", 80), rule);

        var api = File.ReadAllText(Path.Combine(outDir, "docker-compose.api.windows.yml")).Replace("\r\n", "\n");
        Assert.Contains("- 8089:8089", api);
        Assert.DoesNotContain("- 80:80", api);
        Assert.Matches(@"- \d+:80\n", api);
        Assert.Contains("aliases:\n        - api.localhost\n", api);
        Assert.DoesNotContain("api.localhost:8089", api);
    }

    [Fact]
    public async Task HostNames_PinnedWindowsPort_GetsNoReverseProxyOnThatPort()
    {
        var rule = new DekomposeRuleSet { Match = "*", HostNames = { ["api-api"] = "api.localhost:8089" } };

        var outDir = await RunWithRules(Workload("api", "windows", 80) + "\n---\n" + Workload("web", "windows", 8089) + "\n---\n" + Workload("worker", "linux", 8080), rule);

        var report = File.ReadAllText(Path.Combine(outDir, "conversion-report.yaml")).Replace("\r\n", "\n");
        Assert.Contains("port: 80\n", report);
        Assert.Contains("reversePortProxyRequirements", report);
        Assert.DoesNotContain("port: 8089", report);
    }

    [Fact]
    public async Task WindowsOnlyApps_GetNoReverseProxies()
    {
        var outDir = await RunWithRules(AppWithSqlEnv("api", "windows") + "\n---\n" + Workload("web", "windows", 8080), MssqlBothOs("linux"));

        Assert.NotEmpty(Directory.GetFiles(outDir, "docker-compose.mssql.*.yml"));
        Assert.DoesNotContain("reversePortProxyRequirements", File.ReadAllText(Path.Combine(outDir, "conversion-report.yaml")));
    }

    [Theory]
    [InlineData("reports.localhost", "reports.localhost", null)]
    [InlineData("reports.localhost:8089", "reports.localhost", 8089)]
    [InlineData(" reports.localhost:x ", "reports.localhost:x", null)]
    public void SplitHostName_ReadsAnOptionalPort(string value, string name, int? port) =>
        Assert.Equal((name, port), ComposeGenerator.SplitHostName(value));

    [Fact]
    public async Task DependsOn_WaitsForAJobToCompleteAndSkipsAbsentServices()
    {
        var rule = new DekomposeRuleSet { Match = "*", DependsOn = { ["api-api"] = new List<string> { "schema-schema", "not-rendered" } } };

        var outDir = await RunWithRules(string.Join("\n---\n", Workload("api", "linux", 80), WaveJob("schema", 0)), rule);

        var deps = DependsOn(outDir, "api-api");
        Assert.Equal("service_completed_successfully", ((Dictionary<object, object?>)deps["schema-schema"]!)["condition"]);
        Assert.False(deps.ContainsKey("not-rendered"));
    }

    [Fact]
    public async Task RestartAfter_IsEmittedAsAnExtensionFieldOnTheServiceOnly()
    {
        var rule = new DekomposeRuleSet { Match = "*", RestartAfter = { ["api-api"] = new List<string> { "worker-worker", " worker-worker ", "" } } };

        var outDir = await RunWithRules(Workload("api", "linux", 80) + "\n---\n" + Workload("worker", "linux", 8080), rule);

        var api = File.ReadAllText(Path.Combine(outDir, "docker-compose.api.linux.yml")).Replace("\r\n", "\n");
        Assert.Contains("x-crosspose-restart-after:\n    - worker-worker\n", api);
        Assert.DoesNotContain("x-crosspose-restart-after", File.ReadAllText(Path.Combine(outDir, "docker-compose.worker.linux.yml")));
    }

    [Fact]
    public async Task InfraWithInlineDockerfile_IsEmittedAsRealDockerfile()
    {
        var rule = new DekomposeRuleSet
        {
            Match = "*",
            Infrastructure =
            {
                new DekomposeInfraDefinition
                {
                    Name = "mssql",
                    Os = "windows",
                    Build = new Dictionary<string, object?> { ["context"] = ".", ["dockerfile_inline"] = "FROM scratch\nRUN echo hi\n" }
                }
            }
        };

        var outDir = await RunWithRules(AppWithSqlEnv("app", "windows"), rule);

        var compose = File.ReadAllText(Path.Combine(outDir, "docker-compose.mssql.windows.yml"));
        Assert.DoesNotContain("dockerfile_inline", compose);
        Assert.Contains("dockerfile: Dockerfile.mssql.windows", compose);
        Assert.Equal("FROM scratch\nRUN echo hi\n", File.ReadAllText(Path.Combine(outDir, "Dockerfile.mssql.windows")).Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task LinuxHttpGetLivenessProbe_UsesTheProbePathInTheHealthcheck()
    {
        var workload = Workload("api", "linux", 80).Replace(
            "        - containerPort: 80",
            "        - containerPort: 80\n        livenessProbe:\n          httpGet:\n            path: /live\n            port: 80");

        await Run(workload);

        var compose = File.ReadAllText(Directory.GetFiles(Path.Combine(_tempDir, "out"), "docker-compose.api.linux.yml").Single());
        Assert.Contains("http://localhost:80/live", compose);
        Assert.Contains("GET /live HTTP/1.0", compose);
    }

    [Fact]
    public async Task ChartResourceLimits_WithResourceLimits_BecomeComposeMemLimitReservationAndCpus()
    {
        _resourceLimits = true;
        var workload = Workload("api", "linux", 80).Replace(
            "        - containerPort: 80",
            "        - containerPort: 80\n        resources:\n          requests:\n            memory: 256Mi\n            cpu: 100m\n          limits:\n            memory: 1Gi\n            cpu: 1500m");

        await Run(workload);

        var compose = File.ReadAllText(Directory.GetFiles(Path.Combine(_tempDir, "out"), "docker-compose.api.linux.yml").Single());
        Assert.Contains("mem_limit: 1g", compose);
        Assert.Contains("mem_reservation: 256m", compose);
        Assert.Contains("cpus: 1.5", compose);
    }

    [Fact]
    public async Task ChartResourceLimits_ByDefault_LeaveComposeUnlimited()
    {
        await Run(Workload("api", "linux", 80).Replace(
            "        - containerPort: 80",
            "        - containerPort: 80\n        resources:\n          limits:\n            memory: 1Gi\n            cpu: 1500m"));

        var compose = File.ReadAllText(Directory.GetFiles(Path.Combine(_tempDir, "out"), "docker-compose.api.linux.yml").Single());
        Assert.DoesNotContain("mem_limit", compose);
        Assert.DoesNotContain("cpus", compose);
    }
}
