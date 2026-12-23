using Crosspose.Core.Configuration;

namespace Crosspose.Core.Tests.Configuration;

public class ContainerPlatformsTests
{
    [Fact]
    public void Resolve_NoConfiguredValue_MeansBothSoExistingInstallsKeepWorking()
    {
        Assert.Equal(ContainerPlatforms.Both, ContainerPlatformSettings.Resolve(null));
    }

    [Fact]
    public void Resolve_LinuxOnly()
    {
        Assert.Equal(ContainerPlatforms.Linux, ContainerPlatformSettings.Resolve(new[] { "linux" }));
    }

    [Fact]
    public void Resolve_IsCaseInsensitiveAndCombinesValues()
    {
        Assert.Equal(ContainerPlatforms.Both, ContainerPlatformSettings.Resolve(new[] { "Linux", "WINDOWS" }));
    }

    [Fact]
    public void Resolve_EmptyOrUnrecognisedFallsBackToLinux()
    {
        Assert.Equal(ContainerPlatforms.Linux, ContainerPlatformSettings.Resolve(Array.Empty<string>()));
        Assert.Equal(ContainerPlatforms.Linux, ContainerPlatformSettings.Resolve(new[] { "plan9" }));
    }

    [Fact]
    public void CreateDefault_FreshInstallIsLinuxOnly()
    {
        var cfg = CrossposeConfiguration.CreateDefault();

        Assert.Equal(new[] { "linux" }, cfg.Platforms);
        Assert.Equal(ContainerPlatforms.Linux, cfg.EffectivePlatforms);
    }

    [Fact]
    public void ExistingConfigWithoutPlatformsKey_IsTreatedAsBoth()
    {
        var cfg = new CrossposeConfiguration();

        Assert.Null(cfg.Platforms);
        Assert.Equal(ContainerPlatforms.Both, cfg.EffectivePlatforms);
    }

    [Fact]
    public void EnableWindows_AddsWindowsAndKeepsLinux()
    {
        var cfg = CrossposeConfiguration.CreateDefault();

        cfg.EnableWindows();

        Assert.Equal(ContainerPlatforms.Both, cfg.EffectivePlatforms);
    }

    [Fact]
    public void PlatformGate_WindowsWorkloadsWithWindowsDisabled_NeedsConsent()
    {
        var result = PlatformGate.Check(ContainerPlatforms.Linux, new[] { "web-api", "worker" });

        Assert.False(result.Allowed);
        Assert.Equal(new[] { "web-api", "worker" }, result.WindowsWorkloads);
    }

    [Fact]
    public void PlatformGate_NoWindowsWorkloads_IsAllowed()
    {
        Assert.True(PlatformGate.Check(ContainerPlatforms.Linux, Array.Empty<string>()).Allowed);
    }

    [Fact]
    public void PlatformGate_WindowsEnabled_IsAllowedEvenWithWindowsWorkloads()
    {
        Assert.True(PlatformGate.Check(ContainerPlatforms.Both, new[] { "web-api" }).Allowed);
    }

    [Theory]
    [InlineData("linux", ContainerPlatforms.Linux)]
    [InlineData("Windows", ContainerPlatforms.Windows)]
    [InlineData(" BOTH ", ContainerPlatforms.Both)]
    public void ParseCliValue_KnownValues(string value, ContainerPlatforms expected)
    {
        Assert.Equal(expected, ContainerPlatformSettings.ParseCliValue(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mixed")]
    public void ParseCliValue_UnknownValues_AreNull(string? value)
    {
        Assert.Null(ContainerPlatformSettings.ParseCliValue(value));
    }
}