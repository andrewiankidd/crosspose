using Crosspose.Dekompose.Core.Services;

namespace Crosspose.Dekompose.Tests.Services;

public class DekomposeCommandLineTests
{
    [Fact]
    public void Build_ComposeKeepsTheArgumentsTheGuiAlwaysPassed()
    {
        var args = DekomposeCommandLine.Build(new DekomposeCommandRequest(
            "oci://registry.test/charts/web", ["a.yaml", "b.yaml"], "C:/out",
            ChartVersion: "1.2.3", DekomposeConfig: "d.yml", TargetOs: "linux", Profiles: " web,db ", Compress: true, IncludeInfra: true, RemapPorts: true, ResourceLimits: true));

        Assert.Equal("--chart \"oci://registry.test/charts/web\" --values \"a.yaml\" --values \"b.yaml\" --output \"C:/out\" --chart-version \"1.2.3\" --dekompose-config \"d.yml\" --target-os linux --profile \"web,db\" --compress --infra --remap-ports --resource-limits", args);
    }

    [Fact]
    public void Build_MixedOmitsTargetOs()
    {
        var args = DekomposeCommandLine.Build(new DekomposeCommandRequest("web.tgz", [], "out"));

        Assert.Equal("--chart \"web.tgz\" --output \"out\"", args);
    }

    [Theory]
    [InlineData("windows", " --target-os linux")]
    [InlineData("linux", " --target-os linux")]
    [InlineData("mixed", "")]
    public void Build_KubernetesNeverRendersTheWindowsVariant(string targetOs, string expectedTarget)
    {
        var args = DekomposeCommandLine.Build(new DekomposeCommandRequest("web.tgz", ["v.yaml"], "out", Runtime: "kubernetes", TargetOs: targetOs));

        Assert.Equal("--chart \"web.tgz\" --values \"v.yaml\" --output \"out\" --runtime kubernetes" + expectedTarget, args);
    }
}
