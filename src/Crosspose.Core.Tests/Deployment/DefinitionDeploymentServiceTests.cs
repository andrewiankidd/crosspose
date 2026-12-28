using Crosspose.Core.Deployment;

namespace Crosspose.Core.Tests.Deployment;

public class DefinitionDeploymentServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crosspose-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(@"C:\out\my-chart-3.zip", "my-chart")]
    [InlineData(@"C:\out\my-chart.zip", "my-chart")]
    [InlineData(@"C:\out\chart-v2-10.zip", "chart-v2")]
    public void ProjectNameFromBundle_DropsTheBundleNumber(string bundle, string expected) =>
        Assert.Equal(expected, DefinitionDeploymentService.ProjectNameFromBundle(bundle));

    [Fact]
    public async Task ReplaceExisting_ReusesTheProjectAndKeepsDevState()
    {
        var deployments = Path.Combine(_root, "deployments");
        var service = new DefinitionDeploymentService();

        var first = await service.PrepareAsync(Request(Bundle("one", "docker-compose.old.linux.yml"), deployments));
        Directory.CreateDirectory(Path.Combine(first.TargetPath, "dev"));
        File.WriteAllText(Path.Combine(first.TargetPath, "dev", "crosspose-dev.state.yml"), "services: {}");

        var second = await service.PrepareAsync(Request(Bundle("two", "docker-compose.new.linux.yml"), deployments));

        Assert.Equal(first.TargetPath, second.TargetPath);
        Assert.False(File.Exists(Path.Combine(second.TargetPath, "docker-compose.old.linux.yml")));
        Assert.True(File.Exists(Path.Combine(second.TargetPath, "docker-compose.new.linux.yml")));
        Assert.True(File.Exists(Path.Combine(second.TargetPath, "dev", "crosspose-dev.state.yml")));
        Assert.Single(Directory.GetDirectories(deployments));
    }

    [Fact]
    public async Task ChartVersion_ComesFromTheBundleWhenNotGiven()
    {
        var bundle = Bundle("versioned", "docker-compose.app.linux.yml");
        File.WriteAllText(Path.Combine(bundle, "_chart.yaml"), "chartName: my-chart\nchartVersion: 1.2.3\ncreatedAt: 2026-12-28T00:00:00Z\n");
        var deployments = Path.Combine(_root, "deployments");

        var result = await new DefinitionDeploymentService().PrepareAsync(Request(bundle, deployments));

        Assert.Equal("1.2.3", result.Metadata.ChartVersion);
    }

    [Fact]
    public async Task ChartVersion_GivenOneWins()
    {
        var bundle = Bundle("pinned", "docker-compose.app.linux.yml");
        File.WriteAllText(Path.Combine(bundle, "_chart.yaml"), "chartVersion: 1.2.3\n");

        var result = await new DefinitionDeploymentService().PrepareAsync(new DefinitionDeploymentRequest { SourcePath = bundle, BaseDirectory = Path.Combine(_root, "deployments"), ProjectName = "my-chart", ChartVersion = "9.9.9", ReplaceExisting = true });

        Assert.Equal("9.9.9", result.Metadata.ChartVersion);
    }

    private string Bundle(string name, string composeFile)
    {
        var dir = Path.Combine(_root, "bundles", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, composeFile), "services:\n  app:\n    image: app:latest\n");
        return dir;
    }

    private static DefinitionDeploymentRequest Request(string source, string deployments) => new()
    {
        SourcePath = source,
        BaseDirectory = deployments,
        ProjectName = "my-chart",
        ReplaceExisting = true
    };
}
