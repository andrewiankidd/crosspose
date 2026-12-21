using Crosspose.Core.Configuration;
using Crosspose.Dekompose.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Crosspose.Dekompose.Tests.Services;

public class ComposeEnvironmentQuotingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "crosspose-tests", Guid.NewGuid().ToString("N"));

    public ComposeEnvironmentQuotingTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private const string Manifest = """
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: worker
        spec:
          selector:
            matchLabels:
              app: worker
          template:
            metadata:
              labels:
                app: worker
            spec:
              nodeSelector:
                kubernetes.io/os: linux
              containers:
              - name: worker
                image: worker:latest
                env:
                - name: FLAG_ON
                  value: "on"
                - name: FLAG_OFF
                  value: "off"
                - name: FLAG_YES
                  value: "yes"
                - name: LEADING_ZERO
                  value: "0123"
                - name: FLAG_TRUE
                  value: "true"
                - name: EMPTY
                  value: ""
        """;

    [Theory]
    [InlineData("FLAG_ON", "on")]
    [InlineData("FLAG_OFF", "off")]
    [InlineData("FLAG_YES", "yes")]
    [InlineData("LEADING_ZERO", "0123")]
    [InlineData("FLAG_TRUE", "true")]
    [InlineData("EMPTY", "")]
    public async Task GenerateAsync_WritesEveryEnvironmentValueAsDoubleQuotedString(string name, string expected)
    {
        var manifestPath = Path.Combine(_tempDir, "manifest.yaml");
        File.WriteAllText(manifestPath, Manifest);
        var outDir = Path.Combine(_tempDir, "output");
        Directory.CreateDirectory(outDir);

        await new ComposeGenerator(NullLogger<ComposeGenerator>.Instance)
            .GenerateAsync(manifestPath, outDir, "test-net", false, false, Array.Empty<DekomposeRuleSet>(), CancellationToken.None);

        var composeFile = Assert.Single(Directory.GetFiles(outDir, "docker-compose.*linux*.yml"));
        var stream = new YamlStream();
        using (var reader = new StreamReader(composeFile))
            stream.Load(reader);

        var services = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["services"];
        var service = (YamlMappingNode)services.Children.Single().Value;
        var value = (YamlScalarNode)((YamlMappingNode)service["environment"])[name];

        Assert.Equal(expected, value.Value);
        Assert.Equal(ScalarStyle.DoubleQuoted, value.Style);
    }
}
