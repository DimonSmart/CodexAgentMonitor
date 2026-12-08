using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Simulation;
using CodexAgentMonitor.Storage;
using CodexAgentMonitor.Web;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class SimulationTests : IAsyncLifetime
{
    private readonly string workspace = Directory.CreateTempSubdirectory("codex-simulation-").FullName;
    private LocalTelemetryIndex index = null!;
    private TelemetryIngestion ingestion = null!;

    public async Task InitializeAsync()
    {
        index = new LocalTelemetryIndex(Path.Combine(workspace, "codex.sqlite"), Path.Combine(workspace, "simulation.sqlite"));
        await index.InitializeAsync();
        ingestion = new TelemetryIngestion(index);
        await ingestion.StartAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(SimulationScenarioKind.SingleAgent, 1, 1)]
    [InlineData(SimulationScenarioKind.ParallelAgents, 1, 3)]
    [InlineData(SimulationScenarioKind.NestedAgents, 1, 4)]
    [InlineData(SimulationScenarioKind.SequentialAgents, 1, 4)]
    [InlineData(SimulationScenarioKind.Reactivation, 1, 2)]
    [InlineData(SimulationScenarioKind.LongWait, 1, 2)]
    [InlineData(SimulationScenarioKind.ToolRetry, 1, 1)]
    [InlineData(SimulationScenarioKind.MultipleProjects, 3, 3)]
    [InlineData(SimulationScenarioKind.LargeSession, 1, 201)]
    [InlineData(SimulationScenarioKind.IncompleteTelemetry, 1, 2)]
    [InlineData(SimulationScenarioKind.ExecutionOverview, 1, 5)]
    public async Task ScenarioProjectsExpectedExecution(SimulationScenarioKind kind, int sessionCount, int agentCount)
    {
        var updates = new List<IndexUpdate>();
        index.Updated += updates.Add;
        var scenario = new SimulationScenario(kind);
        await ingestion.IngestAsync(scenario, CancellationToken.None);

        var projects = await index.ListSessionsAsync(DataOrigin.Simulation);
        Assert.Equal(sessionCount, projects.Count);
        Assert.All(updates, update => Assert.Equal(DataOrigin.Simulation, update.Origin));
        Assert.True(updates.Count > agentCount);
        var agents = await index.ListAgentsAsync(DataOrigin.Simulation, scenario.PrimarySessionId);
        Assert.Equal(agentCount, agents.Count);
        var operations = await index.ListActivitiesAsync(DataOrigin.Simulation, agents.Select(agent => agent.Id).ToArray(),
            long.MinValue, long.MaxValue);
        Activity Operation(string id) => Assert.Single(operations, op => op.Id == $"operation:{id}");
        var executions = await index.ListExecutionsAsync(DataOrigin.Simulation, scenario.PrimarySessionId, agents);
        var header = await index.ReadSessionHeaderStatisticsAsync(DataOrigin.Simulation, scenario.PrimarySessionId, agents);
        var statistics = (await index.ReadSessionStatisticsAsync(DataOrigin.Simulation, scenario.PrimarySessionId)).Calculate();
        Assert.Equal(statistics.Agents, header.Agents);
        Assert.Equal(statistics.ToolCalls, header.ToolCalls);
        Assert.Equal(statistics.Errors, header.Errors);
        Assert.Equal(statistics.Tokens.Total, header.TotalTokens);
        switch (kind)
        {
            case SimulationScenarioKind.ExecutionOverview:
                var overviewReviewer = Assert.Single(agents, a => a.Name == "Reviewer");
                var reviewerSpans = executions.Where(s => s.AgentId == overviewReviewer.Id).ToArray();
                Assert.Equal(2, reviewerSpans.Length);
                Assert.Equal("turn-1", reviewerSpans[0].RootTurnId);
                Assert.Equal("turn-2", reviewerSpans[1].RootTurnId);
                Assert.Equal("Review the implementation", reviewerSpans[0].Label);
                Assert.Equal("Recheck the patch", reviewerSpans[1].Label);
                Assert.Contains(executions, s => s.Outcome == ExecutionOutcome.Failed);
                Assert.Contains(executions, s => s.Phases.Count > 0);
                Assert.Contains(executions, s => s.IsOpen && s.StartConfidence == Confidence.Estimated);
                var overviewBuilder = Assert.Single(agents, a => a.Name == "Builder");
                Assert.Equal(ExecutionOutcome.Completed, Assert.Single(executions, s => s.AgentId == overviewBuilder.Id).Outcome);
                break;
            case SimulationScenarioKind.SingleAgent:
                Assert.Null(Assert.Single(agents).ParentId);
                Assert.Equal(Confidence.Exact, Operation("edit").Confidence);
                break;
            case SimulationScenarioKind.ParallelAgents:
                Assert.True(Operation("search").EndedAt > Operation("build").StartedAt);
                Assert.True(Operation("build").StartedAt < Operation("lint").StartedAt);
                Assert.True(Operation("build").EndedAt > Operation("lint").EndedAt);
                Assert.Equal(Operation("build").AgentId, Operation("lint").AgentId);
                break;
            case SimulationScenarioKind.NestedAgents:
                var parents = agents.ToDictionary(agent => agent.Name!);
                Assert.Equal(parents["Architect"].Id, parents["Implementer"].ParentId);
                Assert.Equal(parents["Implementer"].Id, parents["Verifier"].ParentId);
                break;
            case SimulationScenarioKind.SequentialAgents:
                var tasks = operations.Where(op => op.Id == "operation:work").OrderBy(op => op.StartedAt).ToArray();
                Assert.Equal(3, tasks.Length);
                Assert.True(tasks[0].EndedAt < tasks[1].StartedAt && tasks[1].EndedAt < tasks[2].StartedAt);
                break;
            case SimulationScenarioKind.Reactivation:
                var reviewer = Assert.Single(agents, agent => agent.Name == "Reviewer");
                Assert.Equal(reviewer.Id, Operation("first-review").AgentId);
                Assert.Equal(reviewer.Id, Operation("second-review").AgentId);
                Assert.Equal("turn-2", Operation("second-review").TurnId);
                break;
            case SimulationScenarioKind.LongWait:
                var wait = Operation("wait");
                Assert.Equal(ActivityKind.WaitingForAgents, wait.Kind);
                Assert.Equal(30_000, wait.EndedAt - wait.StartedAt);
                break;
            case SimulationScenarioKind.ToolRetry:
                Assert.Equal(1, Operation("build-1").ExitCode);
                Assert.Equal("failed", Operation("build-1").Status);
                Assert.Equal(0, Operation("build-2").ExitCode);
                Assert.Equal("completed", Operation("build-2").Status);
                Assert.True(Operation("build-1").EndedAt < Operation("build-2").StartedAt);
                break;
            case SimulationScenarioKind.MultipleProjects:
                Assert.Equal(3, projects.Select(project => project.ProjectId).Where(id => id is not null).Distinct().Count());
                Assert.True(projects.Max(project => project.StartedAt) < projects.Min(project => project.LastObservedAt));
                break;
            case SimulationScenarioKind.LargeSession:
                Assert.Equal(1_600, operations.Count(op => op.Kind == ActivityKind.Tests));
                break;
            case SimulationScenarioKind.IncompleteTelemetry:
                Assert.Equal(Confidence.Unknown, Operation("missing-result").Confidence);
                Assert.Null(Operation("missing-request").StartedAt);
                Assert.Equal(Confidence.Exact, Operation("out-of-order").Confidence);
                Assert.Equal(AgentStatus.Idle, Assert.Single(agents, agent => agent.Name == "Partial worker").Status);
                break;
        }
    }

    [Fact]
    public async Task PauseResumeResetAndShutdownAreSafeToRepeat()
    {
        var playback = new SimulationPlayback(ingestion, index, NullLogger<SimulationPlayback>.Instance);
        var service = (IHostedService)playback;
        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(SimulationSpeed.X1, playback.State.Speed);
            await playback.ResumeAsync();
            await playback.PauseAsync();
            await playback.SetSpeedAsync(SimulationSpeed.X10);
            var session = Assert.IsType<string>(await playback.StartScenarioAsync(SimulationScenarioKind.LongWait));
            Assert.Null(await playback.StartScenarioAsync(SimulationScenarioKind.ToolRetry));
            await UntilAsync(async () => (await index.ListSessionsAsync(DataOrigin.Simulation))
                .Any(item => item.Id == session && item.Status == AgentStatus.Waiting));

            await playback.PauseAsync();
            await playback.PauseAsync();
            Assert.Equal(PlaybackStatus.Paused, playback.State.Status);
            var before = Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation)).LastObservedAt;
            await playback.SetSpeedAsync(SimulationSpeed.X50);
            await Task.Delay(TimeSpan.FromMilliseconds(750));
            Assert.Equal(before, Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation)).LastObservedAt);
            Assert.Null(await playback.StartScenarioAsync(SimulationScenarioKind.ToolRetry));

            await playback.ResumeAsync();
            await playback.ResumeAsync();
            await UntilAsync(() => Task.FromResult(playback.State.Status == PlaybackStatus.Completed));
            Assert.True(Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation)).LastObservedAt > before);

            await playback.SetSpeedAsync(SimulationSpeed.X1);
            Assert.NotNull(await playback.StartScenarioAsync(SimulationScenarioKind.ToolRetry));
            await playback.PauseAsync();
            await playback.ResetAsync();
            await playback.ResetAsync();
            Assert.Equal(PlaybackStatus.Ready, playback.State.Status);
            Assert.Empty(await index.ListSessionsAsync(DataOrigin.Simulation));

            Assert.NotNull(await playback.StartScenarioAsync(SimulationScenarioKind.LongWait));
            await playback.PauseAsync();
            await service.StopAsync(CancellationToken.None);
            Assert.Null(await playback.StartScenarioAsync(SimulationScenarioKind.SingleAgent));
            Assert.Equal(PlaybackStatus.Ready, playback.State.Status);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ResetWaitsForAnAcceptedWriteBeforeClearingHistory()
    {
        var blockedIndex = new BlockingIndex(index);
        using var blockingIngestion = new TelemetryIngestion(blockedIndex);
        await blockingIngestion.StartAsync(CancellationToken.None);
        var playback = new SimulationPlayback(blockingIngestion, index, NullLogger<SimulationPlayback>.Instance);
        try
        {
            Assert.NotNull(await playback.StartScenarioAsync(SimulationScenarioKind.SingleAgent));
            await blockedIndex.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var reset = playback.ResetAsync();
            Assert.Equal(PlaybackStatus.Resetting, playback.State.Status);
            await Assert.ThrowsAsync<TimeoutException>(() => reset.WaitAsync(TimeSpan.FromMilliseconds(100)));
            blockedIndex.Release.SetResult();
            await reset.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Empty(await index.ListSessionsAsync(DataOrigin.Simulation));
            Assert.Equal(PlaybackStatus.Ready, playback.State.Status);
        }
        finally
        {
            blockedIndex.Release.TrySetResult();
            await ((IHostedService)playback).StopAsync(CancellationToken.None);
            await blockingIngestion.StopAsync(CancellationToken.None);
        }
    }

    private sealed class BlockingIndex(LocalTelemetryIndex index) : ITelemetryIndex
    {
        public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SourceCheckpoint?> ReadCheckpointAsync(string sourceKey, CancellationToken token) =>
            index.ReadCheckpointAsync(sourceKey, token);

        public async Task CommitAsync(TelemetryBatch batch, CancellationToken token)
        {
            Accepted.TrySetResult();
            await Release.Task.WaitAsync(token);
            await index.CommitAsync(batch, token);
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition())
            await Task.Delay(20, limit.Token);
    }

    public async Task DisposeAsync()
    {
        await ingestion.StopAsync(CancellationToken.None);
        ingestion.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(workspace, recursive: true);
    }
}
