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

    private async Task<(ConversionSummary Summary, string Report)> Run(params string[] workloadYaml)
    {
        var manifest = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifest, string.Join("\n---\n", workloadYaml));
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(outDir);

        var generator = new ComposeGenerator(NullLogger<ComposeGenerator>.Instance);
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
}
