using Crosspose.Doctor.Core.Checks;

namespace Crosspose.Doctor.Tests.Checks;

public class PodmanContainerAutohealDetectionTests
{
    private const long Now = 1_800_000_000;

    [Theory]
    [InlineData("exited", 1, 0, null, true)]
    [InlineData("exited", 0, 9, null, false)]
    [InlineData("stopped", 137, 0, null, false)]
    [InlineData("exited", 143, 0, null, false)]
    [InlineData("exited", 137, 5, null, true)]
    [InlineData("running", 0, 3992, Now - 1, true)]
    [InlineData("running", 0, 3992, Now - 600, false)]
    [InlineData("running", 0, 1, Now - 1, false)]
    [InlineData("created", 0, 0, null, false)]
    public void IsRestartLooping_CatchesCrashLoopsSampledWhileRunning(string state, int exit, int restarts, long? startedAt, bool expected) =>
        Assert.Equal(expected, PodmanContainerAutohealCheck.IsRestartLooping(state, exit, restarts, startedAt, Now));
}
