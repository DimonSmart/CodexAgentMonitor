using CodexAgentMonitor.Core;
using CodexAgentMonitor.Simulation;

namespace CodexAgentMonitor.Tests;

public sealed class CurrentTurnDurationTests
{
    private static AgentSummary Root(AgentStatus status) => new("root", "session", null, null, null, null,
        null, null, null, null, null, 0, 100000, status);
    private static Activity Turn(string id, long? start, long? end, bool startExact = true, bool endExact = true) =>
        new("root", id, id, ActivityKind.Turn, null, null, start, end, startExact, endExact, false, null);
    private static StatisticsSnapshot Snapshot(AgentStatus status, params Activity[] turns) =>
        new([Root(status)], turns, [], [], []);

    [Fact]
    public void LatestTurnDoesNotIncludeGapsOrChildTurns()
    {
        var child = Turn("child", 9000, 11000) with { AgentId = "child" };
        var snapshot = Snapshot(AgentStatus.Idle, Turn("first", 0, 1000), Turn("second", 5000, 7000), child);
        Assert.Equal((2000L, Confidence.Exact), snapshot.CurrentTurnDuration("session", 20000));
        Assert.Equal(100000, snapshot.Calculate().ObservedSpan);
    }

    [Fact]
    public void ActiveTurnUsesClockAndIsEstimated()
    {
        var snapshot = Snapshot(AgentStatus.Running, Turn("old", 0, 1000), Turn("active", 5000, null));
        Assert.Equal((3000L, Confidence.Estimated), snapshot.CurrentTurnDuration("session", 8000));
        Assert.Equal((4000L, Confidence.Estimated), snapshot.CurrentTurnDuration("session", 9000));
    }

    [Fact]
    public void MissingOrInvalidBoundariesAreUnavailableAndApproximateBoundariesStayEstimated()
    {
        Assert.Equal((null, Confidence.Unknown), Snapshot(AgentStatus.Idle, Turn("missing", null, 5000)).CurrentTurnDuration("session", 7000));
        Assert.Equal((null, Confidence.Unknown), Snapshot(AgentStatus.Idle, Turn("missing", 5000, null)).CurrentTurnDuration("session", 7000));
        Assert.Equal((null, Confidence.Unknown), Snapshot(AgentStatus.Running, Turn("future", 5000, null)).CurrentTurnDuration("session", 4000));
        Assert.Equal((0L, Confidence.Exact), Snapshot(AgentStatus.Idle, Turn("zero", 5000, 5000)).CurrentTurnDuration("session", 7000));
        Assert.Equal((2000L, Confidence.Estimated), Snapshot(AgentStatus.Idle, Turn("estimated", 5000, 7000, false)).CurrentTurnDuration("session", 9000));
    }

    [Fact]
    public async Task SimulationClockRespectsPauseAndSpeed()
    {
        var clock = new SimulationClock(SimulationSpeed.X1);
        await clock.PauseAsync();
        var paused = clock.CurrentElapsed;
        await Task.Delay(100);
        Assert.Equal(paused, clock.CurrentElapsed);
        clock.SetSpeed(SimulationSpeed.X10);
        clock.Resume();
        await Task.Delay(100);
        await clock.PauseAsync();
        Assert.True(clock.CurrentElapsed - paused >= TimeSpan.FromMilliseconds(500));
    }
}
