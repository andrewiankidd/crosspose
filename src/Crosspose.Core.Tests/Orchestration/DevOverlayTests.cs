using Crosspose.Core.Dev;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Crosspose.Core.Tests.Orchestration;

public class DevOverlayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crosspose-tests", Guid.NewGuid().ToString("N"));
    private readonly string _src;

    public DevOverlayTests()
    {
        Directory.CreateDirectory(_root);
        _src = Path.Combine(_root, "my src");
        Directory.CreateDirectory(_src);
        new DevManifest
        {
            Services =
            {
                new DevServiceEntry
                {
                    Service = "web-ui", Workload = "web", Os = "linux",
                    Override = "dev/docker-compose.web.linux.web-ui.dev.yml",
                    DebugOverride = "dev/docker-compose.web.linux.web-ui.debug.yml",
                    Mounts = { new DevMountEntry { Target = "/srv", Variable = "CROSSPOSE_DEV_WEB_UI_0" } }
                },
                new DevServiceEntry
                {
                    Service = "api", Workload = "api", Os = "windows",
                    Override = "dev/docker-compose.api.windows.api.dev.yml",
                    Mounts = { new DevMountEntry { Target = @"C:\app", Variable = "CROSSPOSE_DEV_API_0" } }
                }
            }
        }.Save(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private void Enable(string service, string? path, bool debug = false)
    {
        var state = DevState.Load(_root);
        var svc = state.Get(service);
        svc.Enabled = true;
        svc.Debug = debug;
        var variable = DevManifest.Load(_root).Find(service)!.Mounts[0].Variable;
        if (path is not null) svc.Paths[variable] = path;
        state.Save(_root);
    }

    [Fact]
    public void NothingEnabled_AddsNothing()
    {
        var set = DevOverlayResolver.Resolve(_root, new[] { "web", "api" }, NullLogger.Instance);
        Assert.Empty(set.PodmanFiles);
        Assert.Empty(set.DockerFiles);
    }

    [Fact]
    public void EnabledLinuxService_AddsOverrideAndQuotedWslPath()
    {
        Enable("web-ui", _src, debug: true);
        var set = DevOverlayResolver.Resolve(_root, new[] { "web" }, NullLogger.Instance);

        Assert.Equal(2, set.PodmanFiles.Count);
        Assert.EndsWith("web-ui.dev.yml", set.PodmanFiles[0]);
        Assert.EndsWith("web-ui.debug.yml", set.PodmanFiles[1]);
        var value = set.PodmanEnvironment["CROSSPOSE_DEV_WEB_UI_0"];
        Assert.StartsWith("'/mnt/", value);
        Assert.EndsWith("/my src'", value);
        Assert.Empty(set.DockerFiles);
    }

    [Fact]
    public void EnabledWindowsService_KeepsWindowsPath()
    {
        Enable("api", _src);
        var set = DevOverlayResolver.Resolve(_root, new[] { "api" }, NullLogger.Instance);
        Assert.Single(set.DockerFiles);
        Assert.Equal(Path.GetFullPath(_src), set.DockerEnvironment["CROSSPOSE_DEV_API_0"]);
    }

    [Fact]
    public void MissingFolderOrOtherWorkload_IsLeftOut()
    {
        Enable("web-ui", Path.Combine(_root, "gone"));
        Enable("api", _src);
        Assert.Empty(DevOverlayResolver.Resolve(_root, new[] { "web", "api" }, NullLogger.Instance).PodmanFiles);
        Assert.Empty(DevOverlayResolver.Resolve(_root, new[] { "web" }, NullLogger.Instance).DockerFiles);
    }

    [Theory]
    [InlineData("proj-web-ui-1", "proj", "web-ui")]
    [InlineData("proj_web-ui_1", "proj", "web-ui")]
    [InlineData("web-ui", null, "web-ui")]
    [InlineData("proj-other-1", "proj", null)]
    public void MatchContainer_StripsProjectAndReplica(string container, string? project, string? expected) =>
        Assert.Equal(expected, DevManifest.Load(_root).MatchContainer(container, project)?.Service);

    [Fact]
    public void HintsExpandWorkspace() =>
        Assert.Equal(@"D:\repos\ui\dist", DevHints.Expand(@"{workspace}\ui\dist", @"D:\repos\"));

    [Theory]
    [InlineData("main.js", true)]
    [InlineData("assets/x.png", false)]
    [InlineData("bin/app.dll", true)]
    [InlineData("obj/app.dll", false)]
    [InlineData("bin/app.tmp", false)]
    public void WatchGlobs(string path, bool expected)
    {
        var include = new[] { "*.js", "bin/**" };
        var ignore = new[] { "*.tmp", "obj/**" };
        Assert.Equal(expected, DevWatcher.Matches(
            path,
            include.Select(DevWatcher.GlobToRegex).ToList(),
            ignore.Select(g => (DevWatcher.GlobToRegex(g), !g.Contains('/'))).ToList(),
            include.Select(g => !g.Contains('/')).ToList()));
    }

    [Fact]
    public void QuoteArgument_EscapesQuotes() =>
        Assert.Equal("\"echo \\\"hi\\\"\"", DevController.QuoteArgument("echo \"hi\""));

    [Fact]
    public void LastLine_SkipsPodmanComposesExecutingLine()
    {
        var stderr = "service \"erp-api\" depends on undefined service \"mssql\": invalid compose project\nError: executing /usr/local/bin/docker-compose -p platform up: exit status 1\n";
        Assert.Equal("service \"erp-api\" depends on undefined service \"mssql\": invalid compose project", DevController.LastLine(stderr));
        Assert.Equal("only line", DevController.LastLine("only line"));
    }
}
