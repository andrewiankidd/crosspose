using Crosspose.Dekompose.Core.Services;

namespace Crosspose.Dekompose.Tests.Services;

public class ChartYamlReaderTests
{
    [Fact]
    public void TryParse_ReadsTopLevelNameAndVersion()
    {
        var ok = ChartYamlReader.TryParse(new[] { "apiVersion: v2", "name: platform", "version: 9.2.617" }, out var name, out var version);

        Assert.True(ok);
        Assert.Equal("platform", name);
        Assert.Equal("9.2.617", version);
    }

    [Fact]
    public void TryParse_IgnoresNameAndVersionInsideDependenciesPackagedChartsListFirst()
    {
        var lines = new[]
        {
            "apiVersion: v2",
            "dependencies:",
            "- condition: comms.enabled",
            "  name: comms",
            "  repository: file://../comms",
            "  version: 9.2.58",
            "name: platform",
            "version: 9.2.618-branch"
        };

        var ok = ChartYamlReader.TryParse(lines, out var name, out var version);

        Assert.True(ok);
        Assert.Equal("platform", name);
        Assert.Equal("9.2.618-branch", version);
    }

    [Fact]
    public void TryParse_ReturnsFalseWhenTopLevelKeysMissing()
    {
        Assert.False(ChartYamlReader.TryParse(new[] { "dependencies:", "- name: comms", "  version: 1" }, out _, out _));
    }
}
