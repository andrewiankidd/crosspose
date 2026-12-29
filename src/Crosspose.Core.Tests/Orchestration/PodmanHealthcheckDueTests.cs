using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class PodmanHealthcheckDueTests
{
    [Fact]
    public void Parse_KeepsOnlyContainersUpForTheirInterval()
    {
        var output = "1000\n" +
                     "/rabbitmq 994 10\n" +
                     "/mssql 980 10\n" +
                     "web 900 \n" +
                     "young-default 990 \n" +
                     "created -62135596800 10\n" +
                     "half 998 1.5\n";

        Assert.Equal(["mssql", "web", "half"], PodmanHealthcheckDue.Parse(output));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Error: no such container\n")]
    public void Parse_WithoutAClockLine_ReturnsNull(string output) =>
        Assert.Null(PodmanHealthcheckDue.Parse(output));

    [Fact]
    public void Script_PrintsTheClockThenInspectsEveryNameQuoted()
    {
        var script = PodmanHealthcheckDue.Script(["a-1", "o'b"]);

        Assert.StartsWith("date +%s; podman inspect --format '" + PodmanHealthcheckDue.InspectFormat + "' ", script);
        Assert.Contains("'a-1' 'o'\\''b'", script);
        Assert.EndsWith("; true\n", script);
    }

    [Fact]
    public void LoopScript_RunsStartingContainersOnlyOnceDue()
    {
        var script = PodmanHealthcheckLoop.StartScript;

        Assert.Contains("podman ps -q --filter health=starting | " + PodmanHealthcheckDue.RunDueFromStdin, script);
        Assert.DoesNotContain("--filter health=starting --filter", script);
        Assert.Contains("iv=${2:-30}", script);
        Assert.Contains("podman healthcheck run \"$c\" </dev/null", script);
        Assert.DoesNotContain("'", PodmanHealthcheckDue.RunDueFromStdin);
    }
}
