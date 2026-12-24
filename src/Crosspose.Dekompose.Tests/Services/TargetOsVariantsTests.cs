using Crosspose.Core.Configuration;
using Crosspose.Dekompose.Core.Services;

namespace Crosspose.Dekompose.Tests.Services;

public class TargetOsVariantsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crosspose-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static DekomposeRuleSet WithLinuxVariant() => new()
    {
        TargetOs = new(StringComparer.OrdinalIgnoreCase)
        {
            ["linux"] = new DekomposeTargetOs
            {
                Values = new() { ["erp"] = new Dictionary<object, object> { ["reports"] = new Dictionary<object, object> { ["enabled"] = true } } }
            }
        }
    };

    [Fact]
    public void WriteValuesFiles_WritesTheOverlayForTheTargetedOs()
    {
        var files = TargetOsVariants.WriteValuesFiles([WithLinuxVariant()], "linux", _root);

        var text = File.ReadAllText(Assert.Single(files));
        Assert.Contains("reports:", text);
        Assert.Contains("enabled: true", text);
    }

    [Fact]
    public void WriteValuesFiles_KeepsANumericLookingStringAsAString()
    {
        var rule = new DekomposeRuleSet
        {
            TargetOs = new(StringComparer.OrdinalIgnoreCase)
            {
                ["linux"] = new DekomposeTargetOs
                {
                    Values = new() { ["image"] = new Dictionary<object, object> { ["tag"] = "1667823" } }
                }
            }
        };

        var text = File.ReadAllText(Assert.Single(TargetOsVariants.WriteValuesFiles([rule], "linux", _root)));

        Assert.Contains("tag: \"1667823\"", text);
    }

    [Fact]
    public void WriteValuesFiles_QuotesYaml11BooleanWordsSoHelmKeepsThemAsStrings()
    {
        var rule = new DekomposeRuleSet
        {
            TargetOs = new(StringComparer.OrdinalIgnoreCase)
            {
                ["linux"] = new DekomposeTargetOs
                {
                    Values = new() { ["env"] = new Dictionary<object, object> { ["value"] = "on" } }
                }
            }
        };

        var text = File.ReadAllText(Assert.Single(TargetOsVariants.WriteValuesFiles([rule], "linux", _root)));

        Assert.Contains("value: \"on\"", text);
    }

    [Fact]
    public void WriteValuesFiles_RefusesAnOsTheChartOffersNoVariantFor()
    {
        var ex = Assert.Throws<TargetOsException>(() => TargetOsVariants.WriteValuesFiles([WithLinuxVariant()], "windows", _root));

        Assert.Contains("no windows variant", ex.Message);
    }

    [Fact]
    public void WriteValuesFiles_RefusesAChartWithNoRules()
    {
        Assert.Throws<TargetOsException>(() => TargetOsVariants.WriteValuesFiles([], "linux", _root));
    }

    [Fact]
    public void WriteValuesFiles_RejectsAnUnknownOs()
    {
        Assert.Throws<TargetOsException>(() => TargetOsVariants.WriteValuesFiles([WithLinuxVariant()], "macos", _root));
    }
    [Fact]
    public void ApplyHostNames_AddsOnlyTheTargetedOsNames()
    {
        var rule = new DekomposeRuleSet { HostNames = { ["core-app"] = "core-app.localhost" } };
        rule.TargetOs["linux"] = new DekomposeTargetOs { HostNames = { ["exago-api"] = "exago.localhost" } };
        rule.TargetOs["windows"] = new DekomposeTargetOs { HostNames = { ["scale-api"] = "scale.localhost" } };

        TargetOsVariants.ApplyHostNames([rule], "linux");

        Assert.Equal("exago.localhost", rule.HostNames["exago-api"]);
        Assert.Equal("core-app.localhost", rule.HostNames["core-app"]);
        Assert.False(rule.HostNames.ContainsKey("scale-api"));
    }
}
