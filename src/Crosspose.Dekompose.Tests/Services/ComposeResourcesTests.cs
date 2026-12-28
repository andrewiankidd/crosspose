using Crosspose.Dekompose.Core.Services;

namespace Crosspose.Dekompose.Tests.Services;

public class ComposeResourcesTests
{
    [Theory]
    [InlineData("512Mi", "512m")]
    [InlineData("1Gi", "1g")]
    [InlineData("1.5Gi", "1536m")]
    [InlineData("64Ki", "64k")]
    [InlineData("500M", "500000000")]
    [InlineData("1073741824", "1g")]
    [InlineData("lots", null)]
    public void Memory_ConvertsKubernetesQuantities(string quantity, string? expected) =>
        Assert.Equal(expected, ComposeResources.Memory(quantity));

    [Theory]
    [InlineData("500m", "0.5")]
    [InlineData("2", "2")]
    [InlineData("0.25", "0.25")]
    [InlineData("1500m", "1.5")]
    [InlineData("0", null)]
    [InlineData("many", null)]
    public void Cpus_ConvertsKubernetesQuantities(string quantity, string? expected) =>
        Assert.Equal(expected, ComposeResources.Cpus(quantity));

    [Fact]
    public void From_EmptyResources_GivesNoKeys() =>
        Assert.Empty(ComposeResources.From(new Dictionary<string, object?>()));

    [Fact]
    public void From_ReportsValuesThatAreNotQuantities()
    {
        var skipped = new List<string>();
        var result = ComposeResources.From(new Dictionary<string, object?>
        {
            ["limits"] = new Dictionary<string, object?> { ["memory"] = "big", ["cpu"] = "1" }
        }, skipped);
        Assert.Equal("1", result["cpus"]);
        Assert.False(result.ContainsKey("mem_limit"));
        Assert.Equal(["limits.memory=big"], skipped);
    }
}
