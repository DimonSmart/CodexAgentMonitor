using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Simulation;
using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class CommunicationTests
{
    [Fact]
    public async Task IndexCorrelatesTypedAndModelCallsAndPreservesIncompleteObservations()
    {
        var directory = Directory.CreateTempSubdirectory("codex-communication-");
        try
        {
            var history = Path.Combine(directory.FullName, "codex.db");
            var simulation = Path.Combine(directory.FullName, "simulation.db");
            var index = new LocalTelemetryIndex(history, simulation);
            await index.InitializeAsync();
            var root = Path.Combine(directory.FullName, "rollout-root.jsonl");
            var child = Path.Combine(directory.FullName, "rollout-child.jsonl");
            await File.WriteAllLinesAsync(root,
            [
                """{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"root","agent_path":"/root"}}""",
                """{"timestamp":"2026-12-01T10:00:04Z","type":"event_msg","payload":{"type":"item_completed","thread_id":"root","started_at_ms":1796119202000,"completed_at_ms":1796119204000,"item":{"id":"wait","type":"CollabAgentToolCall","tool":"wait","status":"completed","sender_thread_id":"root","receiver_thread_ids":["worker"]}}}""",
                """{"timestamp":"2026-12-01T10:00:03Z","type":"response_item","payload":{"type":"function_call_output","call_id":"wait","output":"{\"status\":\"done\"}"}}""",
                """{"timestamp":"2026-12-01T10:00:02Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"wait_agent","call_id":"wait","arguments":"{\"timeout_ms\":1000}"}}""",
                """{"timestamp":"2026-12-01T10:00:05Z","type":"response_item","payload":{"type":"function_call","namespace":"functions","name":"send_message","call_id":"unrelated","arguments":"{}"}}""",
                """{"timestamp":"2026-12-01T10:00:05Z","type":"response_item","payload":{"type":"function_call_output","call_id":"unrelated","output":"{\"task_name\":\"/root/other\"}"}}""",
                """{"timestamp":"2026-12-01T10:00:07Z","type":"response_item","payload":{"type":"function_call_output","call_id":"created","output":"{\"task_name\":\"/root/worker\"}"}}""",
                """{"timestamp":"2026-12-01T10:00:07Z","type":"event_msg","payload":{"type":"item_completed","thread_id":"root","completed_at_ms":1796119207000,"item":{"id":"created","type":"SubAgentActivity","kind":"started","agent_thread_id":"worker","agent_path":"/root/worker"}}}""",
                """{"timestamp":"2026-12-01T10:00:06Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"spawn_agent","call_id":"created","arguments":"{\"task_name\":\"worker\",\"message\":\"Review the build\"}"}}""",
                """{"timestamp":"2026-12-01T10:00:08Z","type":"response_item","payload":{"type":"function_call_output","call_id":"another","output":"{\"task_name\":\"/root/standalone\"}"}}""",
                """{"timestamp":"2026-12-01T10:00:06Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"spawn_agent","call_id":"another","arguments":"{}"}}""",
                """{"timestamp":"2026-12-01T10:00:06Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"spawn_agent","call_id":"pending","arguments":"{"}}""",
                """{"type":"response_item","payload":{"type":"agent_message","author":"/root/worker","content":[{"type":"encrypted_content","encrypted_content":"opaque"}]}}"""
            ]);
            await File.WriteAllLinesAsync(child,
            [
                """{"timestamp":"2026-12-01T10:00:01Z","type":"session_meta","payload":{"id":"worker","source":{"subagent":{"thread_spawn":{"parent_thread_id":"root","agent_path":"/root/worker"}}}}}""",
                """{"timestamp":"2026-12-01T10:00:01Z","type":"response_item","payload":{"type":"agent_message","author":"/root/other","recipient":"/root","content":[{"type":"input_text","text":"Inherited message"}]}}""",
                """{"timestamp":"2026-12-01T10:00:02Z","type":"response_item","payload":{"type":"agent_message","author":"/root","recipient":"/root/worker","content":[{"type":"input_text","text":"# /root -> /root/worker\n\nCheck the build"}]}}"""
            ]);
            await ImportAsync(index, root);
            await ImportAsync(index, child);
            var reopened = new LocalTelemetryIndex(history, simulation);
            await reopened.InitializeAsync();
            await ImportAsync(reopened, root);

            var rows = await reopened.ListCommunicationAsync(DataOrigin.Codex, "root");
            Assert.Equal(6, rows.Count);
            var wait = Assert.Single(rows, row => row.Details.Kind == CommunicationKind.Wait);
            Assert.Equal(["worker"], wait.Details.Recipients);
            Assert.Equal("root", wait.Details.Initiator);
            Assert.Equal(1796119202000, wait.At);
            Assert.Equal("completed", wait.Status);
            Assert.Equal("operation:wait", wait.ActivityId);
            var sources = await reopened.ReadActivityOriginalsAsync(DataOrigin.Codex, "root", wait.AgentId,
                wait.ActivityId!, includeLarge: true);
            var output = Assert.Single(sources, source => source.SourceType == "response_item/function_call_output");
            Assert.Equal("""{"status":"done"}""", CodexCommunicationContent.Read(output.Json!).Result);

            var partial = Assert.Single(rows, row => row.At is null);
            Assert.Null(partial.Status);
            Assert.Empty(partial.Details.Recipients);
            Assert.False(partial.CanShowOnTimeline);
            var pending = Assert.Single(rows, row => row.Id == "operation:pending");
            Assert.Equal(CommunicationKind.Spawn, pending.Details.Kind);
            Assert.Empty(pending.Details.Recipients);
            var created = Assert.Single(rows, row => row.Id == "operation:created");
            Assert.Equal(CommunicationKind.Spawn, created.Details.Kind);
            Assert.Equal(["worker"], created.Details.Recipients);
            var standalone = Assert.Single(rows, row => row.Id == "operation:another");
            Assert.Equal(["/root/standalone"], standalone.Details.Recipients);

            var workerRows = await reopened.ListCommunicationAsync(DataOrigin.Codex, "root", "worker");
            Assert.Equal(4, workerRows.Count);
            Assert.Contains(workerRows, row => row.EventId == wait.EventId);
            var addressed = Assert.Single(workerRows, row => row.AgentId == "worker");
            var original = await reopened.ReadOriginalEventAsync(DataOrigin.Codex, "root", "worker", addressed.EventId);
            Assert.Equal("Check the build", CodexCommunicationContent.Read(original!).Message);
            Assert.Empty(await reopened.ListCommunicationAsync(DataOrigin.Simulation, "root"));

            var beforeMigration = await reopened.ListEventsAsync(DataOrigin.Codex, "root", new(), 0, 0);
            await using (var db = new SqliteConnection($"Data Source={history}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = """
                    DROP INDEX EventsByAgentCommunication;
                    DROP VIEW AgentsWithCurrentStatus;
                    ALTER TABLE Agents DROP COLUMN TaskName;
                    DROP INDEX OpenWaitsByAgent;
                    ALTER TABLE Events DROP COLUMN Communication;
                    PRAGMA user_version = 7;
                    INSERT INTO SourcePositions(SourceKey, Checkpoint)
                        SELECT 'pruned', json_set(Checkpoint, '$.Agent.Id', 'pruned') FROM SourcePositions LIMIT 1;
                    """;
                await command.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();
            await reopened.InitializeAsync();
            Assert.Null(await reopened.ReadCheckpointAsync(root, CancellationToken.None));
            Assert.NotNull(await reopened.ReadCheckpointAsync("pruned", CancellationToken.None));
            await ImportAsync(reopened, root);
            await ImportAsync(reopened, child);
            Assert.Equal(rows.Count, (await reopened.ListCommunicationAsync(DataOrigin.Codex, "root")).Count);
            Assert.Equal(beforeMigration.TotalCount,
                (await reopened.ListEventsAsync(DataOrigin.Codex, "root", new(), 0, 0)).TotalCount);

            File.Delete(child);
            Assert.Null(await reopened.ReadOriginalEventAsync(DataOrigin.Codex, "root", "worker", addressed.EventId));
            Assert.Contains(await reopened.ListCommunicationAsync(DataOrigin.Codex, "root"), row => row.EventId == addressed.EventId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SimulationReportsTaskResultAndCorrelatedWaitThroughSameIndex()
    {
        var directory = Directory.CreateTempSubdirectory("simulation-communication-");
        try
        {
            var index = new LocalTelemetryIndex(Path.Combine(directory.FullName, "codex.db"),
                Path.Combine(directory.FullName, "simulation.db"));
            await index.InitializeAsync();
            var scenario = new SimulationScenario(SimulationScenarioKind.ParallelAgents);
            await foreach (var batch in scenario.ReadAsync(CancellationToken.None))
                await index.CommitAsync(batch);

            var rows = await index.ListCommunicationAsync(DataOrigin.Simulation, scenario.PrimarySessionId);
            var task = Assert.Single(rows, row => row.Details.Kind == CommunicationKind.TaskAssignment);
            Assert.Equal(2, task.Details.Recipients.Count);
            Assert.NotNull(task.Details.Message);
            Assert.NotNull(Assert.Single(rows, row => row.Details.Kind == CommunicationKind.Result).Details.Result);
            Assert.Equal("Both agents completed", Assert.Single(rows, row => row.Details.Kind == CommunicationKind.Wait).Details.Result);
            Assert.Empty(await index.ListCommunicationAsync(DataOrigin.Codex, scenario.PrimarySessionId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static async Task ImportAsync(LocalTelemetryIndex index, string path)
    {
        var reader = new CodexLogReader(index, NullLogger<CodexLogReader>.Instance);
        await foreach (var batch in reader.ReadFileAsync(path, CancellationToken.None))
            await index.CommitAsync(batch);
    }
}
