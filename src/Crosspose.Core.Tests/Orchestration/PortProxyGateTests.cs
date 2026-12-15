using Crosspose.Core.Orchestration;
using Xunit;

namespace Crosspose.Core.Tests.Orchestration;

public class PortProxyGateTests
{
    private static ComposeFileEntry Entry(string os, ComposePlatform p) => new("w", os, p, "x.yml");

    private static ComposeProjectLayout Layout(bool windows, bool linux) => new(
        "root", "p",
        windows ? [Entry("windows", ComposePlatform.Docker)] : [],
        linux ? [Entry("linux", ComposePlatform.Podman)] : [],
        false);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void PortProxy_OnlyNeededWhenBothOsesPresent(bool windows, bool linux, bool expected)
        => Assert.Equal(expected, ComposeOrchestrator.NeedsCrossOsPortProxy(Layout(windows, linux)));
}
