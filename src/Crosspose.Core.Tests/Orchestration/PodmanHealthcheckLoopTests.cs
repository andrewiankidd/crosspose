using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class PodmanHealthcheckLoopTests
{
    [Theory]
    [InlineData("UP=4242\n", true, "4242")]
    [InlineData("DOWN\r\n", false, null)]
    [InlineData("", false, null)]
    public void ParseState_ReadsTheMarkerLine(string output, bool up, string? pid)
    {
        var state = PodmanHealthcheckLoop.ParseState(output);
        Assert.Equal(up, state.Up);
        Assert.Equal(pid, state.Pid);
    }

    [Fact]
    public void StartScript_IsIdempotentDetachedAndCoversEveryHealthState()
    {
        var script = PodmanHealthcheckLoop.StartScript;

        Assert.StartsWith($"o=$(cat {PodmanHealthcheckLoop.LegacyPidFile}", script);
        Assert.Contains($"p=$(cat {PodmanHealthcheckLoop.PidFile}", script);
        Assert.NotEqual(PodmanHealthcheckLoop.LegacyPidFile, PodmanHealthcheckLoop.PidFile);
        Assert.Contains("exit 0; fi", script);
        Assert.Contains("setsid nohup sh -c", script);
        Assert.Contains("</dev/null &", script);
        foreach (var state in new[] { "starting", "healthy", "unhealthy" })
            Assert.Contains($"--filter health={state}", script);
        Assert.Contains("podman healthcheck run", script);
        Assert.DoesNotContain("\r", script);
    }
}
