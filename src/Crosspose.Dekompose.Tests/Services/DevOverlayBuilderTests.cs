using Crosspose.Core.Configuration;
using Crosspose.Core.Dev;
using Crosspose.Dekompose.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using YamlDotNet.Serialization;

namespace Crosspose.Dekompose.Tests.Services;

public class DevOverlayBuilderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "crosspose-tests", Guid.NewGuid().ToString("N"));

    public DevOverlayBuilderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static readonly IDeserializer Yaml = new DeserializerBuilder().Build();

    private static DekomposeRuleSet Rules(string yaml) =>
        new DeserializerBuilder().IgnoreUnmatchedProperties().Build().Deserialize<DekomposeConfiguration>(yaml).CustomRules.Single();

    private const string Profiles = """
        custom-rules:
        - match: '*'
          dev:
            web-ui:
              linux:
                mounts:
                - target: /srv
                  hint: '{workspace}\ui\dist'
                watch:
                  debounce-ms: 750
                  ignore: ['*.tmp']
              windows:
                mounts:
                - target: 'C:\crosspose-dev\ui'
                  read-only: true
                entrypoint: [powershell, -Command, 'Copy-Item C:\crosspose-dev\ui\* C:\srv -Recurse -Force; & C:/caddy/start.ps1']
                environment:
                  DEV: 1
                user: ContainerAdministrator
            web-api:
              linux:
                build:
                  hint: '{workspace}\api\bin'
                  dockerfile: Dockerfile.dev
                debug:
                  ports: ['55555:55555']
                  entrypoint: [mono, --debug, app.exe]
                commands:
                - name: stage
                  run: ./stage.sh
            ghost:
              linux:
                mounts:
                - target: /x
        """;

    private static DevOverlayBuilder.ServiceLocation L(string s, string w, string o) => new(s, w, o);

    private DevManifest Write(params DevOverlayBuilder.ServiceLocation[] services) =>
        DevOverlayBuilder.Write(_dir, services, new[] { Rules(Profiles) }, NullLogger.Instance);

    private Dictionary<object, object> Service(string relativeFile, string service)
    {
        var root = Yaml.Deserialize<Dictionary<object, object>>(File.ReadAllText(Path.Combine(_dir, relativeFile)));
        return (Dictionary<object, object>)((Dictionary<object, object>)root["services"])[service];
    }

    [Fact]
    public void MountProfile_WritesBindOverrideWithRequiredVariable()
    {
        var manifest = Write(L("web-ui", "web", "linux"));

        var entry = Assert.Single(manifest.Services);
        Assert.Equal("dev/docker-compose.web.linux.web-ui.dev.yml", entry.Override);
        Assert.Null(entry.DebugOverride);
        var mount = Assert.Single(entry.Mounts);
        Assert.Equal("CROSSPOSE_DEV_WEB_UI_0", mount.Variable);

        var svc = Service(entry.Override, "web-ui");
        var volume = (Dictionary<object, object>)Assert.Single((List<object>)svc["volumes"]);
        Assert.Equal("bind", volume["type"]);
        Assert.Equal("/srv", volume["target"]);
        Assert.StartsWith("${CROSSPOSE_DEV_WEB_UI_0:?", (string)volume["source"]);
        Assert.False(svc.ContainsKey("build"));

        var watch = (Dictionary<object, object>)Assert.Single((List<object>)((Dictionary<object, object>)svc["develop"])["watch"]);
        Assert.Equal("restart", watch["action"]);
        Assert.Equal("${CROSSPOSE_DEV_WEB_UI_0}", watch["path"]);
    }

    [Fact]
    public void ProfileFollowsTheServiceOs()
    {
        var entry = Assert.Single(Write(L("web-ui", "web", "windows")).Services);
        Assert.Equal("windows", entry.Os);
        Assert.Equal(@"C:\crosspose-dev\ui", entry.Mounts.Single().Target);
    }

    [Fact]
    public void RunOverrides_GoInTheDevOverride()
    {
        var entry = Assert.Single(Write(L("web-ui", "web", "windows")).Services);
        var svc = Service(entry.Override, "web-ui");
        var entrypoint = (List<object>)svc["entrypoint"];
        Assert.Equal("powershell", entrypoint[0]);
        Assert.Contains("start.ps1", (string)entrypoint[2]);
        Assert.Equal("1", ((Dictionary<object, object>)svc["environment"])["DEV"]);
        Assert.Equal("true", ((Dictionary<object, object>)Assert.Single((List<object>)svc["volumes"]))["read_only"].ToString()!.ToLowerInvariant());
        Assert.Equal("ContainerAdministrator", svc["user"]);
        Assert.Contains("DEV: \"1\"", File.ReadAllText(Path.Combine(_dir, entry.Override)));
    }

    [Fact]
    public void BuildProfile_UsesLocalImageTagAndDebugOverride()
    {
        var entry = Assert.Single(Write(L("web-api", "api", "linux")).Services);
        Assert.Equal("CROSSPOSE_DEV_WEB_API_BUILD", entry.Build!.Variable);
        Assert.Equal("rebuild", entry.EffectiveAction);
        Assert.Equal("stage", entry.Commands.Single().Name);

        var svc = Service(entry.Override, "web-api");
        Assert.Equal("crosspose-dev/web-api:local", svc["image"]);
        var build = (Dictionary<object, object>)svc["build"];
        Assert.Equal("Dockerfile.dev", build["dockerfile"]);
        Assert.StartsWith("${CROSSPOSE_DEV_WEB_API_BUILD:?", (string)build["context"]);

        var debug = Service(entry.DebugOverride!, "web-api");
        Assert.Equal(new object[] { "55555:55555" }, ((List<object>)debug["ports"]).ToArray());
        Assert.Equal("mono", ((List<object>)debug["entrypoint"])[0]);
    }

    [Fact]
    public void Manifest_RoundTripsAndSkipsServicesNotInTheChart()
    {
        Write(L("web-ui", "web", "linux"), L("web-api", "api", "linux"));

        var loaded = DevManifest.Load(_dir);
        Assert.Equal(new[] { "web-api", "web-ui" }, loaded.Services.Select(s => s.Service).OrderBy(s => s).ToArray());
        Assert.Null(loaded.Find("ghost"));
        Assert.Equal(750, loaded.Find("web-ui")!.EffectiveDebounceMs);
        Assert.Equal("*.tmp", loaded.Find("web-ui")!.Watch!.Ignore.Single());
    }

    [Fact]
    public void NoProfiles_WritesNothing()
    {
        DevOverlayBuilder.Write(_dir, new[] { new DevOverlayBuilder.ServiceLocation("web-ui", "web", "linux") }, Array.Empty<DekomposeRuleSet>(), NullLogger.Instance);
        Assert.False(Directory.Exists(Path.Combine(_dir, "dev")));
    }

    [Fact]
    public async Task Generator_WritesDevFilesBesideTheComposeFiles()
    {
        var manifest = Path.Combine(_dir, "manifest.yaml");
        File.WriteAllText(manifest, """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: web
            spec:
              template:
                spec:
                  containers:
                  - name: ui
                    image: example/ui:1
            """);
        var outDir = Path.Combine(_dir, "out");
        var generator = new ComposeGenerator(NullLogger<ComposeGenerator>.Instance);
        await generator.GenerateAsync(manifest, outDir, "net", false, false, new[] { Rules(Profiles) }, CancellationToken.None);

        var entry = Assert.Single(DevManifest.Load(outDir).Services);
        Assert.Equal("web-ui", entry.Service);
        Assert.True(File.Exists(Path.Combine(outDir, entry.Override)));
        Assert.DoesNotContain(Directory.GetFiles(outDir, "docker-compose.*.yml"), f => f.Contains(".dev."));
    }
}
