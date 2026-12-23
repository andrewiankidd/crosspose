using Crosspose.Doctor.Core.Checks;

namespace Crosspose.Doctor.Tests.Checks;

public class PodmanContainerAutohealCheckTests
{
    [Theory]
    [InlineData("", true)]
    [InlineData("no", true)]
    [InlineData(" No ", true)]
    [InlineData("on-failure", false)]
    [InlineData("always", false)]
    [InlineData("unless-stopped", false)]
    public void OneShotJobsAreNotRestartLoops(string policy, bool oneShot) =>
        Assert.Equal(oneShot, PodmanContainerAutohealCheck.IsOneShotRestartPolicy(policy));
}
