using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;

namespace CodexAgentMonitor.Tests;

public sealed class ExecutionWarningsTests
{
    [Fact]
    public void ReportsThresholdsUsingObservedCountsTimesTokensAndExactFileOverlap()
    {
        var lead = Agent("lead");
        var worker = Agent("worker", lead.Id);
        var first = Operation(lead, "first", 1_000, 6_000, exit: 2);
        var second = Operation(lead, "second", 7_000, 9_000, exit: 2);
        var different = Operation(lead, "different", 7_000, 9_000, exit: 3);
        var unknown = Operation(lead, "unknown", null, 9_000);
        var wait = Operation(lead, "wait", 10_000, 16_000) with { Kind = ActivityKind.WaitingForAgents, EndExact = false };
        var edit = Operation(worker, "edit", 3_000, 6_000);
        var touching = Operation(worker, "touching", 6_000, 7_000);
        var estimated = Operation(worker, "estimated", 3_000, 6_000) with { StartExact = false };
        var turn = Operation(lead, "turn", 1_000, 16_000) with { Kind = ActivityKind.Turn };
        var snapshot = new StatisticsSnapshot([lead, worker], [first, second, different, unknown, wait, edit, touching, estimated, turn],
            [Call(first), Call(second), Call(different), Call(unknown), new(lead.Id, wait.Id, "wait_agent")],
            [
                new(lead.Id, null, 16_000, true, new(80, 40, 20, 10, 100)),
                new(lead.Id, "response", 15_000, false, new(80, 40, 20, 10, 100)),
                new(worker.Id, null, 15_000, true, new(null, null, null, null, 999))
            ],
            [
                File(first, "/shared.cs"), File(edit, "/shared.cs"),
                File(first, "/touching.cs"), File(touching, "/touching.cs"),
                File(first, "/estimated.cs"), File(estimated, "/estimated.cs"),
                File(first, "/read-write.cs"), File(edit, "/read-write.cs", FileOperationKind.Read),
                File(first, "relative.cs"), File(edit, "relative.cs")
            ],
            [new(lead.Id, 1_000), new(worker.Id, 2_000), new(lead.Id, 16_000)]);

        var thresholds = new WarningThresholds(5, 6, 14, 2, 4, 100);
        var warnings = snapshot.AssessWarnings(thresholds, snapshot.Calculate()).At().ToDictionary(item => item.Kind);
        Assert.Equal(Enum.GetValues<WarningKind>().Length, warnings.Count);
        Assert.Equal(new(WarningKind.LongToolCall, "shell", 5_000), warnings[WarningKind.LongToolCall]);
        Assert.Equal(new(WarningKind.LongWait, lead.Id, 6_000, Estimated: true), warnings[WarningKind.LongWait]);
        Assert.Equal(14_000, warnings[WarningKind.EventGap].Value);
        Assert.Equal(new(WarningKind.MatchingExitErrors, "shell", 2, ExitCode: 2), warnings[WarningKind.MatchingExitErrors]);
        Assert.Equal(4, warnings[WarningKind.ManyToolCalls].Value);
        Assert.Equal(100, warnings[WarningKind.HighTokens].Value);
        Assert.Equal("/shared.cs", warnings[WarningKind.ParallelFileChanges].Subject);

        var ownWarnings = snapshot.AssessWarnings(thresholds, snapshot.Calculate(worker.Id), worker.Id).At();
        Assert.Empty(ownWarnings);
    }

    [Fact]
    public void ClockMeasuresOpenObservationsAndSimulationUsesOnlyRecordedTime()
    {
        var lead = Agent("lead", status: AgentStatus.Running);
        var turn = Operation(lead, "turn", 0, null) with { Kind = ActivityKind.Turn };
        var tool = Operation(lead, "tool", 1_000, null);
        var thresholds = new WarningThresholds(ToolSeconds: 2, SilenceSeconds: 3);
        var snapshot = new StatisticsSnapshot([lead], [turn, tool], [Call(tool)], [], [], [new(lead.Id, 1_000)]);
        var live = snapshot.AssessWarnings(thresholds, snapshot.Calculate());
        Assert.Empty(live.At(2_999));
        Assert.Collection(live.At(4_000),
            item => Assert.Equal(new(WarningKind.LongToolCall, "shell", 3_000, Estimated: true, OpenOperation: true), item),
            item => Assert.Equal(new(WarningKind.EventGap, lead.Id, 3_000), item));
        Assert.Empty(snapshot.AssessWarnings(thresholds, snapshot.Calculate(), useObservedClock: true).At(40_000));
        var untimedCompletion = new StatisticsSnapshot([lead], [turn, tool], [Call(tool) with { CompletionObserved = true }],
            [], [], [new(lead.Id, 1_000)]);
        Assert.Equal(WarningKind.EventGap, Assert.Single(untimedCompletion.AssessWarnings(thresholds,
            untimedCompletion.Calculate()).At(4_000)).Kind);

        var completed = turn with { EndedAt = 2_000, EndExact = true };
        var newTurn = turn with { Id = "next-turn", TurnId = "next-turn", StartedAt = 20_000 };
        var resumed = new StatisticsSnapshot([lead], [completed, tool, newTurn], [Call(tool)], [], [],
            [new(lead.Id, 0), new(lead.Id, 1_000), new(lead.Id, 2_000), new(lead.Id, 20_000)]);
        var current = resumed.AssessWarnings(thresholds, resumed.Calculate());
        Assert.Empty(current.At(20_000));
        Assert.Equal(WarningKind.EventGap, Assert.Single(current.At(23_000)).Kind);
    }

    [Fact]
    public async Task PersistsThresholdsAndRejectsInvalidUpdates()
    {
        var directory = Directory.CreateTempSubdirectory("codex-warning-preferences-");
        try
        {
            var history = Path.Combine(directory.FullName, "codex.db");
            var simulation = Path.Combine(directory.FullName, "simulation.db");
            var index = new LocalTelemetryIndex(history, simulation);
            await index.InitializeAsync();
            Assert.Equal(new WarningThresholds(), await index.ReadWarningThresholdsAsync());
            var custom = new WarningThresholds(2, 3, 4, 5, 6, 100);
            await index.SaveWarningThresholdsAsync(custom);
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = index.SaveWarningThresholdsAsync(custom with { MatchingErrors = 1 }); });
            await index.ClearSimulationAsync();
            var reopened = new LocalTelemetryIndex(history, simulation);
            await reopened.InitializeAsync();
            Assert.Equal(custom, await reopened.ReadWarningThresholdsAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static AgentSummary Agent(string id, string? parent = null, AgentStatus status = AgentStatus.Idle) =>
        new() { Id = id, ParentId = parent, Status = status };

    private static Activity Operation(AgentSummary agent, string id, long? start, long? end, int? exit = null) =>
        new(agent.Id, id, "turn", ActivityKind.CommandExecution, id, exit is not null ? "failed" : null,
            start, end, start is not null, end is not null, false, exit);

    private static ObservedToolCall Call(Activity activity) => new(activity.AgentId, activity.Id, "shell");

    private static ObservedFileOperation File(Activity activity, string path, FileOperationKind kind = FileOperationKind.Write) =>
        new(activity.AgentId, activity.Id, activity.Id, activity.EndedAt, new(path, kind));
}
