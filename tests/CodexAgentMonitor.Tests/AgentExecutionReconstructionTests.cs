using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Tests;

public sealed class AgentExecutionReconstructionTests
{
    private static AgentSummary Agent(string id, string? parent = null, AgentStatus status = AgentStatus.Idle) =>
        new(id, "session", parent, id, null, null, null, null, null, null, null, 0, 100, status);
    private static Activity Turn(string agent, string id, long? start, long? end, string? status = "completed") =>
        new(agent, "turn:" + id, id, ActivityKind.Turn, "Turn", status, start, end, true, true, false, null);

    [Fact]
    public void RepeatedTurnsLeaveGapsAndToolFailureDoesNotFailTurn()
    {
        var tool = new Activity("root", "operation:failed", "one", ActivityKind.CommandExecution,
            "Build", "failed", 1, 2, true, true, false, 1);
        var spans = AgentExecutionReconstruction.Build([Agent("root")],
            [Turn("root", "two", 20, 30), tool, Turn("root", "one", 0, 10)], []);
        Assert.Equal(2, spans.Count);
        Assert.All(spans, span => Assert.Equal(ExecutionOutcome.Completed, span.Outcome));
        Assert.DoesNotContain(spans, span => span.Intersects(11, 19));
        Assert.Equal("one", spans[0].RootTurnId);
    }

    [Fact]
    public void SpawnAloneDoesNotCreateAnExecution()
    {
        var spawn = new ExecutionSignal("root", "spawn", EventKind.ToolRequested, "one", 1,
            "child", null, "spawn", new(CommunicationKind.Spawn, "root", ["child"]));
        Assert.Empty(AgentExecutionReconstruction.Build([Agent("root"), Agent("child", "root")], [], [spawn]));
    }

    [Fact]
    public void ExplicitAssignmentLinksChildToParentTurnAndIsStable()
    {
        var assignment = new ExecutionSignal("root", "assignment", EventKind.ToolRequested, "one", 1,
            "child", null, "task", new(CommunicationKind.TaskAssignment, "root", ["child"], "Review"));
        var turns = new[] { Turn("root", "one", 0, 100), Turn("child", "child-turn", 10, 20) };
        var spans = AgentExecutionReconstruction.Build([Agent("root"), Agent("child", "root")], turns, [assignment, assignment]);
        var child = Assert.Single(spans.Where(s => s.AgentId == "child"));
        Assert.Equal("one", child.RootTurnId);
        Assert.Equal("root/turn:one", child.ParentExecutionId);
        Assert.Equal("Review", child.Label);
        Assert.Equal(spans.Select(s => s.Id), AgentExecutionReconstruction.Build(
            [Agent("child", "root"), Agent("root")], turns.Reverse(), [assignment]).Select(s => s.Id));
    }

    [Fact]
    public void OpenUnknownEpisodeIsNotArtificiallyCompleted()
    {
        var span = Assert.Single(AgentExecutionReconstruction.Build([Agent("root")],
            [Turn("root", "one", 10, null, null)], []));
        Assert.Null(span.EndedAt);
        Assert.Equal(Confidence.Unknown, span.EndConfidence);
        Assert.False(span.IsActive);
    }

    [Fact]
    public void ConfirmedWaitIsASeparatePhase()
    {
        var wait = new Activity("root", "operation:wait", "one", ActivityKind.WaitingForAgents,
            "Wait", "completed", 2, 8, true, true, false, null);
        var span = Assert.Single(AgentExecutionReconstruction.Build([Agent("root")],
            [Turn("root", "one", 0, 10), wait], []));
        Assert.Equal(new ExecutionPhase(2, 8, AgentStatus.Waiting, Confidence.Exact, Confidence.Exact), Assert.Single(span.Phases));
    }
}
