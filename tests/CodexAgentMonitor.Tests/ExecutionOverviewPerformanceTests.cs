using System.Diagnostics;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Xunit.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class ExecutionOverviewPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CompareOverviewDataPathsOnSameFourHourSession()
    {
        const string session = "benchmark-root";
        const long epoch = 1_800_000_000_000L;
        const long hour = 3_600_000L;
        const int workers = 100;
        const int operationsPerWorker = 100;
        var workspace = Directory.CreateTempSubdirectory("execution-overview-benchmark-").FullName;
        try
        {
            var index = new LocalTelemetryIndex(Path.Combine(workspace, "codex.sqlite"), Path.Combine(workspace, "simulation.sqlite"));
            await index.InitializeAsync();
            for (var i = 0; i <= workers; i++)
            {
                var id = i == 0 ? session : $"worker-{i}";
                var parent = i == 0 ? null : i % 10 == 0 ? $"worker-{i - 1}" : session;
                var agent = new AgentIdentity(id, session, parent, id, null, null, null, null, null);
                var events = new List<SourceEvent>();
                for (var t = 0; t < 2; t++)
                {
                    var turn = $"{id}-turn-{t}";
                    var start = epoch + t * 2 * hour + i * 1000;
                    var end = epoch + (t * 2 + 2) * hour;
                    events.Add(new(new($"{turn}-start", "simulation.turn", EventKind.TurnStarted, start)
                    {
                        TurnId = turn, ActivityKind = ActivityKind.Turn, StartedAt = start, Label = "Turn"
                    }));
                    if (i > 0)
                    {
                        for (var j = 0; j < operationsPerWorker / 2; j++)
                        {
                            var operation = $"{turn}-operation-{j}";
                            var at = start + (j + 1) * 30_000L;
                            events.Add(new(new($"{operation}-start", "simulation.tool", EventKind.ToolRequested, at)
                            {
                                TurnId = turn, OperationId = operation, ActivityKind = ActivityKind.ToolExecution,
                                StartedAt = at, Label = "Tool"
                            }));
                            events.Add(new(new($"{operation}-end", "simulation.tool", EventKind.OperationCompleted, at + 1000)
                            {
                                TurnId = turn, OperationId = operation, ActivityKind = ActivityKind.ToolExecution,
                                EndedAt = at + 1000, Status = "completed"
                            }));
                        }
                    }
                    events.Add(new(new($"{turn}-end", "simulation.turn", EventKind.TurnCompleted, end)
                    {
                        TurnId = turn, ActivityKind = ActivityKind.Turn, EndedAt = end, Status = "completed"
                    }));
                }
                await index.CommitAsync(new(DataOrigin.Simulation, id, agent, events));
            }

            var agents = await index.ListAgentsAsync(DataOrigin.Simulation, session);
            var ids = agents.Select(a => a.Id).ToArray();
            Assert.Equal(workers + 1, agents.Count);

            async Task<(int Activities, int Events)> OldPath()
            {
                var activities = await index.ListActivitiesAsync(DataOrigin.Simulation, ids, epoch, epoch + 4 * hour);
                var events = await index.ListTimelineEventsAsync(DataOrigin.Simulation, ids, epoch, epoch + 4 * hour);
                _ = (await index.ReadSessionStatisticsAsync(DataOrigin.Simulation, session)).Calculate();
                return (activities.Count, events.Count);
            }
            async Task<(int Episodes, int Phases)> NewPath()
            {
                var spans = await index.ListExecutionsAsync(DataOrigin.Simulation, session, agents);
                _ = await index.ReadSessionHeaderStatisticsAsync(DataOrigin.Simulation, session, agents);
                return (spans.Count, spans.Sum(s => s.Phases.Count));
            }

            // Warm both paths; alternate ordering to reduce first-run and page-cache bias.
            var old = await OldPath();
            var overview = await NewPath();
            Assert.True(old.Activities >= workers * operationsPerWorker);
            Assert.Equal((workers + 1) * 2, overview.Episodes);
            var oldTimes = new List<double>();
            var newTimes = new List<double>();
            async Task MeasureOld()
            {
                var sw = Stopwatch.StartNew();
                await OldPath();
                oldTimes.Add(sw.Elapsed.TotalMilliseconds);
            }
            async Task MeasureNew()
            {
                var sw = Stopwatch.StartNew();
                await NewPath();
                newTimes.Add(sw.Elapsed.TotalMilliseconds);
            }
            for (var i = 0; i < 5; i++)
            {
                if (i % 2 == 0) { await MeasureOld(); await MeasureNew(); }
                else { await MeasureNew(); await MeasureOld(); }
            }
            output.WriteLine($"Agents: {agents.Count}; operations: {workers * operationsPerWorker}; session: 4h");
            output.WriteLine($"Old path: {old.Activities} activities, {old.Events} events; median {oldTimes.Order().ElementAt(2):F2} ms");
            output.WriteLine($"New path: {overview.Episodes} episodes, {overview.Phases} phases; median {newTimes.Order().ElementAt(2):F2} ms");
            output.WriteLine("Data retrieval and projection only; not a browser render or DOM benchmark.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
