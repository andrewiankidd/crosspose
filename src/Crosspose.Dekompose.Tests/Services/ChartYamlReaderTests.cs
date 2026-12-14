using Crosspose.Dekompose.Core.Services;

namespace Crosspose.Dekompose.Tests.Services;

public class ChartYamlReaderTests
{
    [Fact]
    public void TryParse_ReadsTopLevelNameAndVersion()
    {
        var ok = ChartYamlReader.TryParse(new[] { "apiVersion: v2", "name: mychart", "version: 1.2.0" }, out var name, out var version);

        Assert.True(ok);
        Assert.Equal("mychart", name);
        Assert.Equal("1.2.0", version);
    }

    [Fact]
    public void TryParse_IgnoresNameAndVersionInsideDependenciesPackagedChartsListFirst()
    {
        var lines = new[]
        {
            "apiVersion: v2",
            "dependencies:",
            "- condition: notify.enabled",
            "  name: notify",
            "  repository: file://../notify",
            "  version: 1.0.0",
            "name: mychart",
            "version: 1.2.1-branch"
        };

        var ok = ChartYamlReader.TryParse(lines, out var name, out var version);

        Assert.True(ok);
        Assert.Equal("mychart", name);
        Assert.Equal("1.2.1-branch", version);
    }

    [Fact]
    public void TryParse_ReturnsFalseWhenTopLevelKeysMissing()
    {
        Assert.False(ChartYamlReader.TryParse(new[] { "dependencies:", "- name: notify", "  version: 1" }, out _, out _));
    }
}
