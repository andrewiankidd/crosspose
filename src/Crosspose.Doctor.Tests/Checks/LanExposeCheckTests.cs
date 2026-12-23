using Crosspose.Doctor.Core;
using Crosspose.Doctor.Core.Checks;

namespace Crosspose.Doctor.Tests.Checks;

public class LanExposeCheckTests
{
    [Theory]
    [InlineData("lan-expose:35500@10.250.0.0/16", 35500, "10.250.0.0/16")]
    [InlineData("lan-expose:30782@10.0.0.4", 30782, "10.0.0.4")]
    public void ParsesPortAndSource(string key, int port, string source)
    {
        Assert.True(LanExposeCheck.TryParse(key, out var p, out var s));
        Assert.Equal(port, p);
        Assert.Equal(source, s);
    }

    [Theory]
    [InlineData("lan-expose:35500")]
    [InlineData("lan-expose:35500@")]
    [InlineData("lan-expose:35500@any")]
    [InlineData("lan-expose:0@10.0.0.0/8")]
    [InlineData("lan-expose:35500@10.0.0.0/33")]
    [InlineData("port-proxy:35500")]
    public void RejectsKeysWithoutAValidSourceRange(string key) =>
        Assert.False(LanExposeCheck.TryParse(key, out _, out _));

    [Fact]
    public void KeyRoundTrips() =>
        Assert.Equal("lan-expose:35500@10.250.0.0/16", new LanExposeCheck(35500, "10.250.0.0/16").AdditionalKey);
}
