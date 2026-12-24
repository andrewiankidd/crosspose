using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class WslPodmanStopTests
{
    [Theory]
    [InlineData("crosspose-data\r\nother\r\n", true)]
    [InlineData("c\0r\0o\0s\0s\0p\0o\0s\0e\0-\0d\0a\0t\0a\0\r\0\n\0", true)]
    [InlineData("crosspose-data-old\r\n", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsRunning_MatchesTheDistroLineOnly(string? output, bool expected) =>
        Assert.Equal(expected, WslPodmanStop.IsRunning(output, "crosspose-data"));
}
