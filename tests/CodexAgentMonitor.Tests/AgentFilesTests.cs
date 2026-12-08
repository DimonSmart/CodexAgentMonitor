using System.Text.Json;
using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Simulation;
using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class AgentFilesTests
{
    [Fact]
    public async Task IndexReportsConfirmedFileOperationsAndKeepsSimulationIsolated()
    {
        var directory = Directory.CreateTempSubdirectory("codex-file-operations-");
        try
        {
            var historyPath = Path.Combine(directory.FullName, "codex.db");
            var simulationPath = Path.Combine(directory.FullName, "simulation.db");
            var index = new LocalTelemetryIndex(historyPath, simulationPath);
            await index.InitializeAsync();
            var root = Path.Combine(directory.FullName, "rollout-files.jsonl");
            var child = Path.Combine(directory.FullName, "rollout-child.jsonl");
            const long start = 1796119201000;
            const string shared = "/example/shared.cs";
            string read = Command("read", 0, shared, start, start + 1000);
            await File.WriteAllLinesAsync(root,
            [
                """{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"root","cwd":"/example"}}""",
                read, read,
                Command("failed-read", 1, "/example/failed.cs", start, start + 1000),
                Completed(new { type = "CommandExecution", id = "compound", status = "completed", exit_code = 0,
                    parsed_cmd = new[] { new { type = "read", path = "/example/skipped-read.cs" },
                        new { type = "read", path = "/example/other-path.cs" } } }, start, start + 1000),
                Completed(new { type = "CommandExecution", id = "untyped", status = "completed", exit_code = 0,
                    command = "echo /example/mention-only.cs" }, start, start + 1000),
                Completed(new { type = "FileChange", id = "edit", status = "completed",
                    changes = new Dictionary<string, object>
                    {
                        [shared] = new { type = "update", unified_diff = "-before\n+after" },
                        ["/example/new.cs"] = new { type = "add", content = "new text" },
                        ["/example/deleted.cs"] = new { type = "delete", content = "old text" }
                    } }, start + 2000, start + 4000),
                Completed(new { type = "FileChange", id = "declined", status = "declined",
                    changes = new Dictionary<string, object> { ["/example/skipped.cs"] = new { type = "update" } }
                    }, start, start + 1000),
                Command("second-read", 0, shared, start + 5000, start + 6000)
            ]);
            await File.WriteAllLinesAsync(child,
            [
                """{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"child","cwd":"/example","source":{"subagent":{"thread_spawn":{"parent_thread_id":"root"}}}}}""",
                """{"timestamp":"2026-12-01T10:00:01Z","type":"event_msg","payload":{"type":"task_started","turn_id":"turn-1"}}""",
                Command("child-parallel-read", 0, shared, start + 500, start + 700),
                Command("child-read", 0, shared, start + 2500, start + 3000)
            ]);

            await IngestAsync(index, root);
            await IngestAsync(index, child);
            var reopened = new LocalTelemetryIndex(historyPath, simulationPath);
            await reopened.InitializeAsync();
            await IngestAsync(reopened, root);

            var snapshot = await reopened.ReadSessionStatisticsAsync(DataOrigin.Codex, "root");
            var operations = snapshot.AgentFiles("root").ToDictionary(item => item.Kind);
            Assert.Equal(4, operations.Count);
            Assert.Equal((shared, 2, start + 6000, false), (operations[FileOperationKind.Read].Path,
                operations[FileOperationKind.Read].Count, operations[FileOperationKind.Read].LastInteractionAt!.Value,
                operations[FileOperationKind.Read].PotentialConflict));
            Assert.True(operations[FileOperationKind.Write].PotentialConflict);
            Assert.True(Assert.Single(snapshot.AgentFiles("child")).PotentialConflict);
            Assert.Equal("/example/new.cs", operations[FileOperationKind.Create].Path);
            Assert.Equal("/example/deleted.cs", operations[FileOperationKind.Delete].Path);
            var change = Assert.Single(operations[FileOperationKind.Write].Changes);
            var json = await reopened.ReadOriginalEventAsync(DataOrigin.Codex, "root", "root", change.EventId);
            Assert.Equal("-before\n+after", CodexFileChange.Read(Assert.IsType<string>(json), shared)?.Content);
            File.Delete(root);
            Assert.Null(await reopened.ReadOriginalEventAsync(DataOrigin.Codex, "root", "root", change.EventId));

            var simulation = new SimulationScenario(SimulationScenarioKind.ParallelAgents);
            await foreach (var batch in simulation.ReadAsync(default))
                await reopened.CommitAsync(batch);
            var simulatedAgent = simulation.PrimarySessionId + "-analysis";
            Assert.True(Assert.Single((await reopened.ReadSessionStatisticsAsync(DataOrigin.Simulation, simulation.PrimarySessionId))
                .AgentFiles(simulatedAgent)).PotentialConflict);
            Assert.Empty((await reopened.ReadSessionStatisticsAsync(DataOrigin.Codex, simulation.PrimarySessionId))
                .AgentFiles(simulatedAgent));
            Assert.Empty((await reopened.ReadSessionStatisticsAsync(DataOrigin.Simulation, "root")).AgentFiles("root"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MigrationPreservesKnownReadsAndModificationCounts()
    {
        var directory = Directory.CreateTempSubdirectory("codex-file-migration-");
        try
        {
            var historyPath = Path.Combine(directory.FullName, "codex.db");
            var simulationPath = Path.Combine(directory.FullName, "simulation.db");
            var index = new LocalTelemetryIndex(historyPath, simulationPath);
            await index.InitializeAsync();
            await using (var db = new SqliteConnection($"Data Source={historyPath}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = """
                    DROP INDEX EventsByAgentCommunication;
                    DROP VIEW AgentsWithCurrentStatus;
                    DROP INDEX OpenWaitsByAgent;
                    ALTER TABLE Events DROP COLUMN Communication;
                    PRAGMA user_version = 6;
                    INSERT INTO Agents(Id, SessionId) VALUES ('root', 'root');
                    INSERT INTO Activities(AgentId, Id, Kind, StartExact, EndExact, IsPoint, ExitCode)
                    VALUES ('root', 'operation:read', 0, 0, 0, 0, 0);
                    INSERT INTO Events(AgentId, Id, SourceKey, SourceType, Kind, ActivityId, FileAccesses)
                    VALUES ('root', 'read', 'source', 'event_msg/item_completed/CommandExecution', 0, 'operation:read',
                            '[{"Path":"observed.read","IsWrite":false}]'),
                           ('root', 'write', 'source', 'event_msg/item_completed/FileChange', 0, NULL,
                            '[{"Path":"observed.change","IsWrite":true}]'),
                           ('root', 'uncertain', 'source', 'event_msg/item_completed/CommandExecution', 0, NULL,
                            '[{"Path":"uncertain.read","IsWrite":false}]');
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await index.InitializeAsync();
            var snapshot = await index.ReadSessionStatisticsAsync(DataOrigin.Codex, "root");
            Assert.Equal("observed.read", Assert.Single(snapshot.AgentFiles("root")).Path);
            Assert.Equal(1, snapshot.Calculate().FilesWritten);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    internal static string Completed(object item, long start, long end) => JsonSerializer.Serialize(new
    {
        timestamp = DateTimeOffset.FromUnixTimeMilliseconds(end + 1), type = "event_msg",
        payload = new { type = "item_completed", turn_id = "turn-1", started_at_ms = start, completed_at_ms = end, item }
    });

    private static string Command(string id, int exitCode, string path, long start, long end) =>
        Completed(new { type = "CommandExecution", id, status = "completed", exit_code = exitCode,
            command = $"cat {path}", parsed_cmd = new[] { new { type = "read", path } } }, start, end);

    private static async Task IngestAsync(LocalTelemetryIndex index, string path)
    {
        var reader = new CodexLogReader(index, NullLogger<CodexLogReader>.Instance);
        await foreach (var batch in reader.ReadFileAsync(path, default))
            await index.CommitAsync(batch);
    }
}
