using Crosspose.Core.Orchestration;
using Xunit;

namespace Crosspose.Core.Tests.Orchestration;

public class PodmanRestartAfterTests
{
    private const string Compose = """
        services:
          app:
            image: a
            x-crosspose-restart-after: [register]
          register:
            image: b
        """;

    private static PodmanContainerInfo C(string svc, string state, int exit = 0) => new($"p_{svc}_1", svc, state, "", exit);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Map = PodmanStartGate.ParseRestartAfter([Compose]);

    [Fact]
    public void ParsesTheExtensionField() => Assert.Equal(["register"], Map["app"]);

    [Fact]
    public void RestartsOnceAfterTheTriggerFinishes()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restarted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Empty(PodmanStartGate.DueRestarts(Map, [C("app", "running"), C("register", "running")], seen, restarted));
        Assert.True(PodmanStartGate.AwaitingRestartTrigger(Map, [C("app", "running"), C("register", "running")], restarted));

        var due = PodmanStartGate.DueRestarts(Map, [C("app", "running"), C("register", "exited", 1)], seen, restarted);
        Assert.Equal(["app"], due);
        restarted.Add("app");
        Assert.Empty(PodmanStartGate.DueRestarts(Map, [C("app", "running"), C("register", "exited", 1)], seen, restarted));
    }

    [Fact]
    public void ATriggerFinishedBeforeThisUpDoesNotFire()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restarted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(PodmanStartGate.DueRestarts(Map, [C("app", "running"), C("register", "exited")], seen, restarted));
        Assert.False(PodmanStartGate.AwaitingRestartTrigger(Map, [C("app", "running"), C("register", "exited")], restarted));
    }
}
