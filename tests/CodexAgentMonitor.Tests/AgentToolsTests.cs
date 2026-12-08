using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Tests;

public sealed class AgentToolsTests
{
    [Fact]
    public void AggregatesOnlySelectedAgentAndDoesNotInventMissingDurations()
    {
        Activity Call(string agent, string id, long? start, long? end, bool exact, string? status) =>
            new(agent, id, null, ActivityKind.ToolExecution, null, status, start, end, exact, exact, false, null);
        var snapshot = new StatisticsSnapshot([], [
            Call("a", "operation:1", 0, 1000, true, "failed"),
            Call("a", "operation:2", 1000, null, false, null),
            Call("b", "operation:3", 0, 5000, true, "completed")],
            [new("a", "operation:1", "mcp__server__lookup"), new("a", "operation:2", "mcp__server__lookup"),
             new("b", "operation:3", "mcp__server__lookup")], [], []);
        var group = Assert.Single(snapshot.AgentTools("a"));
        Assert.Equal(new ToolIdentity("server", "lookup"), group.Identity);
        Assert.Equal(2, group.Calls);
        Assert.Equal(1, group.Errors);
        Assert.Null(group.Duration);
        Assert.Null(group.MeanDuration);
        Assert.Equal(new ToolIdentity(null, "exec_command"), ToolIdentity.FromName("exec_command"));
        var estimate = new ToolCallGroup(new(null, "test"), [Call("a", "operation:4", 0, 0, false, "completed")], 1);
        Assert.Equal(0, estimate.Duration);
        Assert.True(estimate.Estimated);
    }
}
