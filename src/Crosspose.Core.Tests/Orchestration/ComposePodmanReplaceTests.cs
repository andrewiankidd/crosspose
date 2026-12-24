using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class ComposePodmanReplaceTests
{
    [Theory]
    [InlineData(ComposePlatform.Podman, true, false, true)]
    [InlineData(ComposePlatform.Podman, true, true, false)]
    [InlineData(ComposePlatform.Podman, false, false, false)]
    [InlineData(ComposePlatform.Docker, true, false, false)]
    public void UsesPodmanReplace_OnlyForPodmanComposeUp(ComposePlatform platform, bool upOrRecreate, bool dockerCompose, bool expected) =>
        Assert.Equal(expected, ComposeOrchestrator.UsesPodmanReplace(platform, upOrRecreate, dockerCompose));
}
