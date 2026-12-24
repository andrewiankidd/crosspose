using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class WslProbeTests
{
    [Fact]
    public void Classify_EchoAnswered_IsResponsive()
    {
        var result = WslProbe.Classify("dev", true, "ok\n", timedOut: false);

        Assert.True(result.Responsive);
        Assert.False(result.Hung);
    }

    [Fact]
    public void Classify_ServiceTimeoutCodeInUtf16Output_IsHung()
    {
        var output = string.Join("\0", "A connection attempt failed\r\nError code: Wsl/Service/0x8007274c".ToCharArray());

        var result = WslProbe.Classify("dev", false, output, timedOut: false);

        Assert.True(result.Hung);
        Assert.Contains("wsl --terminate dev", result.Detail);
        Assert.Contains("0x8007274c", result.Detail);
    }

    [Fact]
    public void Classify_NoAnswerInTime_IsHung()
    {
        var result = WslProbe.Classify("dev", false, string.Empty, timedOut: true);

        Assert.True(result.Hung);
        Assert.Contains("no answer in time", result.Detail);
    }

    [Fact]
    public void Classify_SilentMinusOneExit_IsHung()
    {
        var result = WslProbe.Classify("dev", false, "\n", timedOut: false, exitCode: -1);

        Assert.True(result.Hung);
    }

    [Fact]
    public void Classify_ProcessNotStarted_IsNotHung()
    {
        var result = WslProbe.Classify("dev", false, "\nCommand not found: wsl", timedOut: false, exitCode: -1);

        Assert.False(result.Hung);
    }

    [Fact]
    public void Classify_OtherFailure_IsNotAccessibleButNotHung()
    {
        var result = WslProbe.Classify("dev", false, "\nThere is no distribution with the supplied name.\n", timedOut: false);

        Assert.False(result.Responsive);
        Assert.False(result.Hung);
        Assert.EndsWith("There is no distribution with the supplied name.", result.Detail);
    }
}
