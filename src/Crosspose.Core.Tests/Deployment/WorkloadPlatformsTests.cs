using System.IO.Compression;
using Crosspose.Core.Configuration;
using Crosspose.Core.Deployment;

namespace Crosspose.Core.Tests.Deployment;

public class WorkloadPlatformsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wp-" + Guid.NewGuid().ToString("N"));

    public WorkloadPlatformsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(new[] { "docker-compose.erp-api.linux.yml", "docker-compose.mssql.infra.yml" }, ContainerPlatforms.Linux)]
    [InlineData(new[] { "docker-compose.hello.windows.yml" }, ContainerPlatforms.Windows)]
    [InlineData(new[] { "docker-compose.hello.linux.yml", "docker-compose.hello.windows.yml" }, ContainerPlatforms.Both)]
    [InlineData(new[] { "_chart.yaml", "docker-compose.yml", "rendered.yaml" }, ContainerPlatforms.None)]
    public void FromFileNames_ClassifiesByOsSuffix(string[] names, ContainerPlatforms expected)
    {
        Assert.Equal(expected, WorkloadPlatforms.FromFileNames(names));
    }

    [Fact]
    public void FromDeployments_LinuxOnlyDeployment_IsLinux()
    {
        var deployments = Path.Combine(_root, "deployments");
        Touch(Path.Combine(deployments, "platform", "docker-compose.erp-api.linux.yml"));
        Touch(Path.Combine(deployments, "platform", "docker-compose.mssql.infra.yml"));
        Assert.Equal(ContainerPlatforms.Linux, WorkloadPlatforms.FromDeployments(deployments));
    }

    [Fact]
    public void FromDeployments_NothingDeployed_IsNone()
    {
        Assert.Equal(ContainerPlatforms.None, WorkloadPlatforms.FromDeployments(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void FromNewestOutput_UsesOnlyTheNewestBundle()
    {
        var outputs = Path.Combine(_root, "outputs");
        Directory.CreateDirectory(outputs);
        var oldZip = Path.Combine(outputs, "old.zip");
        WriteZip(oldZip, "docker-compose.hello.windows.yml");
        File.SetLastWriteTimeUtc(oldZip, DateTime.UtcNow.AddHours(-2));
        WriteZip(Path.Combine(outputs, "new.zip"), "docker-compose.erp-api.linux.yml");
        Assert.Equal(ContainerPlatforms.Linux, WorkloadPlatforms.FromNewestOutput(outputs));
    }

    [Fact]
    public void Detect_UnionsDeploymentsAndNewestOutput()
    {
        var deployments = Path.Combine(_root, "deployments");
        Touch(Path.Combine(deployments, "platform", "docker-compose.erp-api.linux.yml"));
        var outputs = Path.Combine(_root, "outputs");
        Touch(Path.Combine(outputs, "hello", "docker-compose.hello.windows.yml"));
        Assert.Equal(ContainerPlatforms.Both, WorkloadPlatforms.Detect(deployments, outputs));
    }

    private static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "services: {}\n");
    }

    private static void WriteZip(string path, string entryName)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry(entryName).Open());
        writer.Write("services: {}\n");
    }
}
