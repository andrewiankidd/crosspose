using Crosspose.Core.Configuration;
using Crosspose.Doctor.Core;
using Crosspose.Doctor.Core.Checks;

namespace Crosspose.Doctor.Tests.Checks;

public class PodmanDockerComposeProviderCheckTests
{
    [Theory]
    [InlineData("Docker Compose version v5.8.1\n", true)]
    [InlineData(">>>> Executing external compose provider \"/usr/local/bin/docker-compose\".\nDocker Compose version v5.8.1", true)]
    [InlineData("podman-compose version 1.5.0\npodman version 5.7.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsDockerComposeProvider_OnlyAcceptsDockerCompose(string? output, bool expected) =>
        Assert.Equal(expected, PodmanDockerComposeProviderCheck.IsDockerComposeProvider(output));

    [Fact]
    public void InstallScript_VerifiesThePinnedSha256BeforeInstalling()
    {
        var script = PodmanDockerComposeProviderCheck.InstallScript();

        foreach (var (arch, sum) in PodmanDockerComposeProviderCheck.Sha256ByArch)
            Assert.Contains($"{arch}) sum={sum}", script);
        Assert.Contains($"releases/download/{PodmanDockerComposeProviderCheck.Version}/docker-compose-linux-$arch", script);
        var verify = script.IndexOf("sha256sum -c", StringComparison.Ordinal);
        var install = script.IndexOf("install -m 0755", StringComparison.Ordinal);
        Assert.True(verify > 0 && install > verify);
        Assert.Contains("exit 4", script);
        Assert.DoesNotContain("\r", script);
    }

    [Fact]
    public void ConfigureScript_WritesAUserDropInThatOverridesContainersConf()
    {
        var script = PodmanDockerComposeProviderCheck.ConfigureScript();

        Assert.Contains("containers/containers.conf.d", script);
        Assert.Contains(PodmanDockerComposeProviderCheck.ProviderConfFile, script);
        Assert.Contains($"compose_providers = [\"{PodmanDockerComposeProviderCheck.InstallPath}\"]", script);
        Assert.Contains("compose_warning_logs = false", script);
        Assert.DoesNotContain("\r", script);
    }

    [Theory]
    [InlineData("UP=/run/podman/podman.sock\n", true, "/run/podman/podman.sock")]
    [InlineData("DOWN=/run/user/1000/podman/podman.sock\r\n", false, "/run/user/1000/podman/podman.sock")]
    [InlineData("", false, null)]
    public void ApiSocket_ParseProbe_ReadsTheMarkerLine(string output, bool up, string? socket)
    {
        var parsed = PodmanApiSocketCheck.ParseProbe(output);
        Assert.Equal(up, parsed.Up);
        Assert.Equal(socket, parsed.Socket);
    }

    [Fact]
    public void ApiSocket_StartScript_DetachesTheServiceAndWaitsForItToAnswer()
    {
        var script = PodmanApiSocketCheck.StartScript;

        Assert.Contains("/run/podman/podman.sock", script);
        Assert.Contains("setsid nohup podman system service --time=0", script);
        Assert.Contains("</dev/null &", script);
        Assert.Contains("podman --url \"unix://$s\" version", script);
        Assert.DoesNotContain("\r", script);
    }

    [Fact]
    public void Catalog_RegistersBothChecksForLinuxOnly()
    {
        var linux = CheckCatalog.LoadAll(platforms: ContainerPlatforms.Linux);
        var windows = CheckCatalog.LoadAll(platforms: ContainerPlatforms.Windows);

        Assert.Contains(linux, c => c.Name == "podman-docker-compose");
        Assert.Contains(linux, c => c.Name == "podman-api-socket");
        Assert.DoesNotContain(windows, c => c.Name is "podman-docker-compose" or "podman-api-socket");
        Assert.True(linux.Single(c => c.Name == "podman-api-socket").AutoFix);
        Assert.True(linux.Single(c => c.Name == "podman-healthcheck-loop").AutoFix);
        Assert.DoesNotContain(windows, c => c.Name == "podman-healthcheck-loop");
    }
}

public class PodmanCreatedContainerComposeCommandTests
{
    [Fact]
    public void ComposeUpCommand_UsesPodmanComposeVerbWithDockerCompose()
    {
        Assert.Equal("podman compose -p 'p' -f 'a.yml' up -d", PodmanCreatedContainerCheck.ComposeUpCommand(true, "-p 'p'", "-f 'a.yml'"));
        Assert.Equal("podman-compose --podman-run-args=--replace -p 'p' -f 'a.yml' up -d", PodmanCreatedContainerCheck.ComposeUpCommand(false, "-p 'p'", "-f 'a.yml'"));
    }
}
