using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class StatisticsTests
{
    [Fact]
    public void PerAgentUnionsPreserveConcurrencyAndScope()
    {
        var root = new AgentSummary { Id = "root", StartedAt = 0, LastObservedAt = 10_000 };
        var child = new AgentSummary { Id = "child", ParentId = root.Id, StartedAt = 2_000, LastObservedAt = 8_000 };
        var nested = new AgentSummary { Id = "nested", ParentId = child.Id, StartedAt = 4_000, LastObservedAt = 6_000 };
        var snapshot = new StatisticsSnapshot([root, child, nested],
        [
            Interval("root", "turn", ActivityKind.Turn, 0, 10_000),
            Interval("root", "operation:a", ActivityKind.ToolExecution, 0, 5_000),
            Interval("root", "operation:b", ActivityKind.ToolExecution, 3_000, 7_000),
            Interval("root", "waiting", ActivityKind.WaitingForAgents, 7_000, 9_000),
            Interval("child", "work", ActivityKind.ModelInference, 2_000, 8_000),
            Interval("nested", "work", ActivityKind.FileReading, 4_000, 6_000),
            Interval("nested", "open", ActivityKind.ModelInference, 5_000, null)
        ],
        [new("root", "operation:a", "test"), new("root", "operation:b", "test")],
        [
            new("root", null, 2, true, new(80, 20, 20, 5, 100)),
            new("root", null, 3, true, new(80, 20, 20, 5, 100)),
            new("root", "r1", 1, false, new(80, 20, 20, 5, 100)),
            new("root", "r1", 4, false, new(80, 20, 20, 5, 100)),
            new("child", null, 8, true, new(180, 90, 50, 25, 230)),
            new("child", "r1", 6, false, new(30, 0, 10, 5, 40)),
            new("nested", "r1", 6, false, new(0, null, 0, null, 0))
        ],
        [
            new(child.Id, "first", null, 2_500, new("/workspace/a", FileOperationKind.Read)),
            new(child.Id, "second", null, 3_000, new("/workspace/a", FileOperationKind.Read)),
            new(nested.Id, "third", null, 5_000, new("/workspace/a", FileOperationKind.Read)),
            new(nested.Id, "fourth", null, 6_000, new("/workspace/a", FileOperationKind.Write))
        ]);

        var session = snapshot.Calculate();
        Assert.Equal(10_000, session.ObservedSpan);
        Assert.Equal(16_000, session.Time.Active);
        Assert.Equal(2_000, session.Time.Waiting);
        Assert.Equal(7_000, session.Time.Tool);
        Assert.Equal(9_000, Assert.Single(session.Tools).Duration);
        Assert.Equal(6_000, session.Time.Model);
        Assert.Equal(3, session.PeakConcurrency);
        Assert.Equal(1.6, session.MeanConcurrency);
        Assert.Equal(2, session.Depth);
        Assert.Equal(1_000, session.LongestGap);
        Assert.Equal(new TokenUsage(110, 20, 30, 10, 140), session.Tokens);
        Assert.Equal(3, session.ModelRequests);
        Assert.Equal(1, session.FilesRead);
        Assert.Equal(1, session.FilesWritten);

        var self = snapshot.Calculate(child.Id, includeSubagents: false);
        Assert.Equal(1, self.Agents);
        Assert.Null(self.FilesWritten);
        Assert.Equal(40, self.Tokens.Total);
        var subtree = snapshot.Calculate(child.Id);
        Assert.Equal(2, subtree.Agents);
        Assert.Equal(1, subtree.Depth);
        Assert.Equal(8_000, subtree.Time.Active);
        Assert.Equal(1, subtree.FilesWritten);
        Assert.Equal(0, subtree.AgentTokens.Last().Total);

        var missing = new StatisticsSnapshot([new AgentSummary { Id = "unknown" }], [], [], [], []).Calculate();
        Assert.Null(missing.ObservedSpan);
        Assert.Null(missing.Time.Active);
        Assert.Null(missing.Tokens.Total);
        Assert.Null(missing.MeanOperation);
        Assert.Null(missing.ModelRequests);
    }

    [Fact]
    public async Task IndexReadsTypedMetricsPerProjectAndKeepsOriginsSeparate()
    {
        var directory = Directory.CreateTempSubdirectory("codex-statistics-index-");
        try
        {
            var index = new LocalTelemetryIndex(Path.Combine(directory.FullName, "codex.db"),
                Path.Combine(directory.FullName, "simulation.db"));
            await index.InitializeAsync();
            var reader = new CodexLogReader(index, NullLogger<CodexLogReader>.Instance);
            foreach (var name in new[] { "rollout-root.jsonl", "rollout-worker.jsonl", "rollout-nested.jsonl" })
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Desktop", name);
                await foreach (var batch in reader.ReadFileAsync(path, default))
                    await index.CommitAsync(batch);
            }
            var pathWithTokenUsage = Path.Combine(directory.FullName, "rollout-statistics.jsonl");
            await File.WriteAllTextAsync(pathWithTokenUsage, """
                {"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"example","cwd":"/example/desktop"}}
                {"timestamp":"2026-12-01T10:00:01Z","type":"token_usage_record","payload":{"response_id":"response-1","usage":{"input_tokens":10,"cached_input_tokens":3,"output_tokens":5,"reasoning_output_tokens":2}}}
                {"timestamp":"2026-12-01T10:00:02Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"total_tokens":15}}}}
                {"timestamp":"2026-12-01T10:00:03Z","type":"event_msg","payload":{"type":"item_completed","item":{"type":"CommandExecution","id":"command-1","status":"completed","exit_code":0,"parsed_cmd":[{"type":"read","path":"src/main.cs"}]}}}
                """ + "\n");
            await foreach (var batch in reader.ReadFileAsync(pathWithTokenUsage, default))
                await index.CommitAsync(batch);

            var source = DataOrigin.Codex;
            var sessions = await index.ListSessionsAsync(source);
            var desktop = sessions.Single(session => session.Id == "desktop-root");
            var example = sessions.Single(session => session.Id == "example");
            Assert.Equal(desktop.ProjectId, example.ProjectId);
            var project = (await index.ReadProjectStatisticsAsync(source, desktop.ProjectId!)).Calculate();
            Assert.Equal(4, project.Agents);
            Assert.Equal(new TokenUsage(10, 3, 5, 2, 15), project.Tokens);
            Assert.Equal(1, project.FilesRead);
            Assert.Equal(1, project.FilesWritten);
            Assert.Equal(0, (await index.ReadProjectStatisticsAsync(DataOrigin.Simulation, desktop.ProjectId!)).Calculate().Agents);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static Activity Interval(string agent, string id, ActivityKind kind, long start, long? end) =>
        new(agent, id, null, kind, null, null, start, end, true, true, false, null);
}
