using System.Security.Cryptography;
using System.Text;
using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Simulation;
using CodexAgentMonitor.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class TelemetryPipelineTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("codex-monitor-").FullName;

    [Fact]
    public async Task CliAndDesktopLogsProduceOneSessionTreeAndCorrelatedOperations()
    {
        var index = await OpenIndexAsync();
        foreach (var name in new[] { "Desktop/rollout-nested.jsonl", "Desktop/rollout-worker.jsonl",
                     "Desktop/rollout-root.jsonl", "Cli/rollout-cli.jsonl" })
            await IngestFileAsync(index, Fixture(name));

        var sessions = await index.ListSessionsAsync(DataOrigin.Codex);
        Assert.Equal(2, sessions.Count);
        var agents = await index.ListAgentsAsync(DataOrigin.Codex, "desktop-root");
        Assert.Equal(3, agents.Count);
        Assert.Equal("desktop-worker", Assert.Single(agents, agent => agent.Name == "Verifier").ParentId);
        Assert.Equal("desktop-root", Assert.Single(agents, agent => agent.Name == "Scout").ParentId);

        var activities = await index.ListActivitiesAsync(DataOrigin.Codex, agents.Select(agent => agent.Id).ToArray(),
            long.MinValue, long.MaxValue);
        var wait = Assert.Single(activities, activity => activity.Kind == ActivityKind.WaitingForAgents);
        Assert.Equal(Confidence.Exact, wait.Confidence);
        Assert.Equal(3_000, wait.EndedAt - wait.StartedAt);
        var command = Assert.Single(activities, activity => activity.Kind == ActivityKind.CommandExecution);
        Assert.Equal(0, command.ExitCode);
        Assert.True(command.EndedAt > wait.StartedAt);
        Assert.DoesNotContain(activities, activity => activity.Id.Contains("inherited", StringComparison.Ordinal));
        var executionProjection = await index.ListExecutionsAsync(DataOrigin.Codex, "desktop-root", agents);
        Assert.Contains(executionProjection, span => span.AgentId == "desktop-root" && span.Phases.Count > 0);
        Assert.Contains(executionProjection, span => span.AgentId == "desktop-worker" && span.TurnId == "worker-turn");
        Assert.DoesNotContain(executionProjection, span => span.TurnId?.Contains("inherited", StringComparison.Ordinal) == true);
        var rebuiltProjection = await index.ListExecutionsAsync(DataOrigin.Codex, "desktop-root", agents);
        Assert.Equal(executionProjection.Select(span => span.Id), rebuiltProjection.Select(span => span.Id));

        var cli = await index.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue);
        var cliCall = Assert.Single(cli, activity => activity.Id == "operation:call_cli_a");
        Assert.Equal(Confidence.Estimated, cliCall.Confidence);
        Assert.Null(cliCall.ExitCode);
    }

    [Fact]
    public async Task ExplicitTaskNameIsIndexedWithoutChangingNicknameOrPath()
    {
        var index = await OpenIndexAsync();
        var log = Path.Combine(workspace, "rollout-task-name.jsonl");
        await File.WriteAllLinesAsync(log,
        [
            """{"type":"session_meta","payload":{"id":"named-worker","session_id":"root","parent_thread_id":"root","agent_nickname":"Scout","agent_path":"/root/path_name","task_name":"idd_factory_worker_b0006_0003"}}"""
        ]);
        await IngestFileAsync(index, log);
        index = await OpenIndexAsync();
        var agent = Assert.Single(await index.ListAgentsAsync(DataOrigin.Codex, "root"));
        Assert.Equal("Scout", agent.Name);
        Assert.Equal("/root/path_name", agent.Path);
        Assert.Equal("idd_factory_worker_b0006_0003", agent.TaskName);
        Assert.Equal("Idd factory worker b0006 0003", agent.DisplayName);
        var page = await index.ListEventsAsync(DataOrigin.Codex, "root", new(), 0, 10);
        Assert.Equal(agent.DisplayName, Assert.Single(page.Events).AgentDisplayName);
    }

    [Fact]
    public async Task AgentDisplayNameWorksAfterMigratingVersionNineIndex()
    {
        var index = await OpenIndexAsync();
        var log = Path.Combine(workspace, "rollout-old-task-name.jsonl");
        await File.WriteAllLinesAsync(log,
        [
            """{"type":"session_meta","payload":{"id":"named-worker","session_id":"root","parent_thread_id":"root","agent_nickname":"Scout","agent_path":"/root/idd_factory_worker_b0006_0003"}}"""
        ]);
        await IngestFileAsync(index, log);
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(workspace, "codex.sqlite")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = """
                DROP VIEW AgentsWithCurrentStatus;
                ALTER TABLE Agents DROP COLUMN TaskName;
                CREATE VIEW AgentsWithCurrentStatus AS SELECT * FROM Agents;
                PRAGMA user_version = 9;
                """;
            await command.ExecuteNonQueryAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        index = await OpenIndexAsync();
        var agent = Assert.Single(await index.ListAgentsAsync(DataOrigin.Codex, "root"));
        Assert.Null(agent.TaskName);
        Assert.Equal("Scout", agent.Name);
        Assert.Equal("/root/idd_factory_worker_b0006_0003", agent.Path);
        Assert.Equal("Idd factory worker b0006 0003", agent.DisplayName);
        Assert.NotEmpty((await index.ListEventsAsync(DataOrigin.Codex, "root", new(), 0, 10)).Events);
    }

    [Fact]
    public async Task CorrelatedWaitsSurviveRestartAndClearIndependently()
    {
        const string agentId = "waiting-root";
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-live-wait.jsonl");
        var fixture = await File.ReadAllLinesAsync(Fixture("Desktop/rollout-waiting.jsonl"));
        var next = 0;
        async Task Append(int count, AgentStatus expected)
        {
            await File.AppendAllLinesAsync(path, fixture.Skip(next).Take(count));
            next += count;
            await IngestFileAsync(index, path);
            await AssertStatus(expected);
        }

        async Task AssertStatus(AgentStatus expected)
        {
            var agent = Assert.Single(await index.ListAgentsAsync(DataOrigin.Codex, agentId));
            Assert.Equal(agentId, agent.Id);
            Assert.Equal(expected, agent.Status);
            Assert.Equal(expected, Assert.Single(await index.ListSessionsAsync(DataOrigin.Codex)).Status);
        }

        await Append(2, AgentStatus.Running);
        await Append(2, AgentStatus.Waiting);
        await Append(1, AgentStatus.Waiting);
        index = await OpenIndexAsync();
        await AssertStatus(AgentStatus.Waiting);

        var simulationAgent = new AgentIdentity(agentId, agentId, null, null, null, null, null, null, null);
        await index.CommitAsync(new(DataOrigin.Simulation, "wait-test", simulationAgent,
            [
                new(new("simulation-turn", "simulation", EventKind.TurnStarted, 1) { TurnId = "root-turn" }),
                new(new("simulation-result", "simulation", EventKind.ToolResult, 2) { OperationId = "call_second" })
            ]));
        Assert.Equal(AgentStatus.Running, Assert.Single(await index.ListAgentsAsync(DataOrigin.Simulation, agentId)).Status);
        await index.ClearSimulationAsync();
        await AssertStatus(AgentStatus.Waiting);

        await Append(1, AgentStatus.Waiting);
        await Append(1, AgentStatus.Running);
        await Append(1, AgentStatus.Running);
        await Append(1, AgentStatus.Running);
        await Append(1, AgentStatus.Waiting);
        await Append(1, AgentStatus.Running);
        await Append(1, AgentStatus.Waiting);
        await Append(1, AgentStatus.Idle);
        await Append(1, AgentStatus.Idle);
        await Append(1, AgentStatus.Running);

        var updates = new List<IndexUpdate>();
        index.Updated += updates.Add;
        var previousCount = (await index.ListEventsAsync(DataOrigin.Codex, agentId, new(), 0, 0)).TotalCount;
        await File.AppendAllLinesAsync(path, fixture.Skip(2).Take(4));
        await IngestFileAsync(index, path);
        Assert.Single(updates);
        Assert.Equal(previousCount + 4, (await index.ListEventsAsync(DataOrigin.Codex, agentId, new(), 0, 0)).TotalCount);
        await IngestFileAsync(index, path);
        Assert.Single(updates);
        await AssertStatus(AgentStatus.Running);
        Assert.Equal(new FileInfo(path).Length, (await index.ReadCheckpointAsync(path))!.Offset);
        var activities = await index.ListActivitiesAsync(DataOrigin.Codex, [agentId], long.MinValue, long.MaxValue);
        var waits = activities.Where(activity => activity.Kind == ActivityKind.WaitingForAgents).ToArray();
        Assert.Equal(6, waits.Length);
        Assert.Equal(Confidence.Exact, Assert.Single(waits, activity => activity.Id == "operation:call_typed").Confidence);
    }

    [Fact]
    public async Task WaitResultWithoutTimeClearsObservedWaitWithoutInventingRunningStatus()
    {
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-unknown-wait.jsonl");
        await File.WriteAllLinesAsync(path,
        [
            """{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"partial"}}""",
            """{"timestamp":"2026-12-01T10:00:01Z","type":"response_item","payload":{"type":"function_call","name":"wait_agent","namespace":"collaboration","call_id":"","arguments":"{}"}}""",
            """{"timestamp":"2026-12-01T10:00:01Z","type":"response_item","payload":{"type":"function_call","name":"wait_agent","namespace":"unrelated_tools","call_id":"other","arguments":"{}"}}"""
        ]);
        await IngestFileAsync(index, path);
        Assert.Equal(AgentStatus.Unknown, Assert.Single(await index.ListAgentsAsync(DataOrigin.Codex, "partial")).Status);
        await File.AppendAllLinesAsync(path,
        [
            """{"timestamp":"2026-12-01T10:00:02Z","type":"response_item","payload":{"type":"function_call","name":"wait_agent","namespace":"collaboration","call_id":"confirmed","arguments":"{}"}}"""
        ]);
        await IngestFileAsync(index, path);
        Assert.Equal(AgentStatus.Waiting, Assert.Single(await index.ListAgentsAsync(DataOrigin.Codex, "partial")).Status);
        await File.AppendAllLinesAsync(path,
        [
            """{"type":"response_item","payload":{"type":"function_call_output","call_id":"confirmed","output":"redacted"}}"""
        ]);
        await IngestFileAsync(index, path);
        Assert.Equal(AgentStatus.Unknown, Assert.Single(await index.ListAgentsAsync(DataOrigin.Codex, "partial")).Status);
        var activity = await index.GetActivityAsync(DataOrigin.Codex, "partial", "operation:confirmed");
        Assert.Null(activity!.EndedAt);
    }

    [Fact]
    public async Task PartialLineRemainsPendingAndSurvivesProcessRestart()
    {
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-live.jsonl");
        var fixture = await File.ReadAllLinesAsync(Fixture("Cli/rollout-cli.jsonl"));
        var prefix = string.Join('\n', fixture.Take(4)) + "\n";
        var partial = fixture[4][..^5];
        await File.WriteAllTextAsync(path, prefix + partial);
        var updates = new List<IndexUpdate>();
        index.Updated += updates.Add;
        await IngestFileAsync(index, path);

        Assert.Single(updates);
        Assert.Equal(Encoding.UTF8.GetByteCount(prefix), (await index.ReadCheckpointAsync(path))!.Offset);
        var initial = await index.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue);
        Assert.Equal(Confidence.Unknown, Assert.Single(initial, op => op.Id == "operation:call_cli_a").Confidence);

        var restarted = await OpenIndexAsync();
        await File.AppendAllTextAsync(path, fixture[4][^5..] + "\n" + string.Join('\n', fixture.Skip(5)) + "\n");
        await IngestFileAsync(restarted, path);
        var completed = await restarted.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue);
        Assert.Equal(Confidence.Estimated, Assert.Single(completed, op => op.Id == "operation:call_cli_a").Confidence);
        Assert.Equal(new FileInfo(path).Length, (await restarted.ReadCheckpointAsync(path))!.Offset);

        var noUpdates = new List<IndexUpdate>();
        restarted.Updated += noUpdates.Add;
        await IngestFileAsync(restarted, path);
        Assert.Empty(noUpdates);
        Assert.Equal(prefix + string.Join('\n', fixture.Skip(4)) + "\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task LargeToolResultIsIndexedOnlyAfterItsNewlineAndLoadedOnRequest()
    {
        const string agentId = "large-result";
        const string activityId = "operation:large-call";
        const int payloadSize = 17 * 1024 * 1024;
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-large-result.jsonl");
        var prefix = """
            {"timestamp":"2026-01-01T00:00:00Z","type":"session_meta","payload":{"id":"large-result"}}
            {"timestamp":"2026-01-01T00:00:01Z","type":"response_item","payload":{"type":"function_call","name":"read","call_id":"large-call","arguments":"{}"}}
            """ + "\n";
        const string resultStart = """{"payload":{"output":"начало \"quoted\" """;
        const string resultEnd = """ конец","call_id":"large-call","type":"function_call_output"},"type":"response_item","timestamp":"2026-01-01T00:00:02Z"}""";
        const string nextEvent = """{"type":"event_msg","payload":{"type":"error"}}""";
        await File.WriteAllTextAsync(path, prefix + "\uFEFF" + resultStart);
        await using (var output = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            var chunk = Enumerable.Repeat((byte)'x', 64 * 1024).ToArray();
            for (var written = 0; written < payloadSize; written += chunk.Length)
                await output.WriteAsync(chunk);
        }

        await IngestFileAsync(index, path);
        Assert.Equal(Encoding.UTF8.GetByteCount(prefix), (await index.ReadCheckpointAsync(path))!.Offset);
        Assert.Equal(2, (await index.ListEventsAsync(DataOrigin.Codex, agentId, new(), 0, 0)).TotalCount);
        Assert.Null((await index.GetActivityAsync(DataOrigin.Codex, agentId, activityId))!.EndedAt);

        index = await OpenIndexAsync();
        await File.AppendAllTextAsync(path, resultEnd + "\r\n" + nextEvent + "\n");
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(workspace, "codex.sqlite")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_large_checkpoint BEFORE UPDATE ON SourcePositions
                BEGIN SELECT RAISE(ABORT, 'test checkpoint failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => IngestFileAsync(index, path));
            Assert.Equal(Encoding.UTF8.GetByteCount(prefix), (await index.ReadCheckpointAsync(path))!.Offset);
            Assert.Equal(2, (await index.ListEventsAsync(DataOrigin.Codex, agentId, new(), 0, 0)).TotalCount);
            command.CommandText = "DROP TRIGGER reject_large_checkpoint";
            await command.ExecuteNonQueryAsync();
        }

        index = await OpenIndexAsync();
        await IngestFileAsync(index, path);

        var page = await index.ListEventsAsync(DataOrigin.Codex, agentId, new(), 0, 10);
        Assert.Equal(4, page.TotalCount);
        Assert.Contains(page.Events, entry => entry.SourceType == ErrorSourceType);
        var result = Assert.Single(page.Events, entry => entry.Kind == EventKind.ToolResult);
        Assert.Equal(activityId, result.ActivityId);
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T00:00:02Z").ToUnixTimeMilliseconds(), result.ObservedAt);
        var initial = await index.ReadActivityOriginalsAsync(DataOrigin.Codex, agentId, agentId, activityId, includeLarge: false);
        Assert.Null(Assert.Single(initial, original => original.Deferred).Json);

        var expanded = await index.ReadActivityOriginalsAsync(DataOrigin.Codex, agentId, agentId, activityId, includeLarge: true);
        var original = Assert.Single(expanded, entry => entry.SourceType == result.SourceType);
        Assert.False(original.Deferred);
        Assert.NotNull(original.Json);
        Assert.Equal(resultStart.Length + payloadSize + resultEnd.Length, original.Json.Length);
        Assert.StartsWith(resultStart, original.Json);
        Assert.EndsWith(resultEnd, original.Json);
        Assert.Equal(new FileInfo(path).Length, (await index.ReadCheckpointAsync(path))!.Offset);

        index = await OpenIndexAsync();
        await IngestFileAsync(index, path);
        Assert.Equal(page.Events.Select(entry => entry.Id),
            (await index.ListEventsAsync(DataOrigin.Codex, agentId, new(), 0, 10)).Events.Select(entry => entry.Id));

        File.Delete(path);
        Assert.Null(await index.ReadOriginalEventAsync(DataOrigin.Codex, agentId, agentId, result.Id));
    }

    [Fact]
    public async Task LargeFileChangesPreserveMetadataAndMalformedRecordsStayInTheOccurrenceChain()
    {
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-large-change.jsonl");
        var body = new string('x', 300 * 1024);
        const string changeStart = """{"type":"event_msg","payload":{"type":"item_completed","item":{"changes":{"src/a.cs":{"unified_diff":""" + "\"";
        const string changeEnd = "\"" + ""","type":"update"}},"id":"edit","type":"FileChange","status":"completed"}}}""";
        var malformed = changeStart + body + "\\q" + changeEnd;
        var change = changeStart + body + changeEnd;
        string[] lines = [OccurrenceMetadata, malformed, change, OccurrenceError];
        await File.WriteAllTextAsync(path, string.Join("\n", lines) + "\n");
        await IngestFileAsync(index, path);

        var events = await index.ListEventsAsync(DataOrigin.Codex, "occurrences", new(), 0, 10);
        Assert.Equal(3, events.TotalCount);
        var changeEvent = Assert.Single(events.Events, entry => entry.Kind == EventKind.OperationCompleted);
        var statistics = await index.ReadSessionStatisticsAsync(DataOrigin.Codex, "occurrences");
        var file = Assert.Single(statistics.AgentFiles("occurrences"));
        Assert.Equal("src/a.cs", file.Path);
        Assert.Equal(FileOperationKind.Write, file.Kind);
        Assert.Equal(changeEvent.Id, Assert.Single(file.Changes).EventId);

        var chain = new byte[SHA256.HashSizeInBytes];
        foreach (var line in lines)
            chain = SHA256.HashData([.. chain, .. SHA256.HashData(Encoding.UTF8.GetBytes(line))]);
        var checkpoint = await index.ReadCheckpointAsync(path);
        Assert.Equal(Convert.ToHexString(chain), checkpoint!.RecordChain);
        Assert.Equal(new FileInfo(path).Length, checkpoint.Offset);
    }

    [Fact]
    public async Task FailedCheckpointWriteRollsBackProjectionAndCanBeRetried()
    {
        var index = await OpenIndexAsync();
        var path = Fixture("Cli/rollout-cli.jsonl");
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(workspace, "codex.sqlite")}");
        await connection.OpenAsync();
        await using var sql = connection.CreateCommand();
        sql.CommandText = """
            CREATE TRIGGER reject_checkpoint BEFORE INSERT ON SourcePositions
            BEGIN SELECT RAISE(ABORT, 'test checkpoint failure'); END;
            """;
        await sql.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => IngestFileAsync(index, path));
        Assert.Null(await index.ReadCheckpointAsync(path));
        Assert.Empty(await index.ListSessionsAsync(DataOrigin.Codex));

        sql.CommandText = "DROP TRIGGER reject_checkpoint";
        await sql.ExecuteNonQueryAsync();
        await IngestFileAsync(index, path);
        Assert.Single(await index.ListSessionsAsync(DataOrigin.Codex));
        Assert.Equal(new FileInfo(path).Length, (await index.ReadCheckpointAsync(path))!.Offset);
    }

    [Fact]
    public async Task MoveAndReplacementDoNotDuplicateAlreadyIndexedEvents()
    {
        var index = await OpenIndexAsync();
        var first = Path.Combine(workspace, "rollout-first.jsonl");
        var moved = Path.Combine(workspace, "rollout-moved.jsonl");
        File.Copy(Fixture("Cli/rollout-cli.jsonl"), first);
        await IngestFileAsync(index, first);
        File.Move(first, moved);
        await IngestFileAsync(index, moved);

        File.Copy(Fixture("Desktop/rollout-root.jsonl"), first);
        await IngestFileAsync(index, first);
        Assert.Equal(2, (await index.ListSessionsAsync(DataOrigin.Codex)).Count);
        var activities = await index.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue);
        Assert.Single(activities, activity => activity.Id == "operation:call_cli_a");
        Assert.Equal("desktop-root", (await index.ReadCheckpointAsync(first))!.Agent!.Id);
    }

    private const string OccurrenceMetadata = """
        {"timestamp":"2026-01-01T00:00:00Z","type":"session_meta","payload":{"id":"occurrences"}}
        """;
    private const string OccurrenceError = """
        {"timestamp":"2026-01-01T00:00:01Z","type":"event_msg","payload":{"type":"error"}}
        """;
    private const string OccurrenceTokens = """
        {"timestamp":"2026-01-01T00:00:02Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"total_tokens":6}}}}
        """;
    private const string ErrorSourceType = "event_msg/error";

    [Fact]
    public async Task IdenticalRecordsKeepSeparateOccurrencesAcrossRestartAndMove()
    {
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-occurrences.jsonl");
        var moved = Path.Combine(workspace, "rollout-moved.jsonl");
        await File.WriteAllLinesAsync(path, [OccurrenceMetadata, OccurrenceError, OccurrenceError,
            OccurrenceTokens, OccurrenceTokens]);
        await IngestFileAsync(index, path);
        var originalIds = await CheckOccurrencesAsync(index, total: 5, errors: 2);

        var restarted = await OpenIndexAsync();
        await IngestFileAsync(restarted, path);
        Assert.Equal(originalIds, await CheckOccurrencesAsync(restarted, total: 5, errors: 2));
        File.Move(path, moved);
        await IngestFileAsync(restarted, moved);
        Assert.Equal(originalIds, await CheckOccurrencesAsync(restarted, total: 5, errors: 2));
        foreach (var id in originalIds)
            Assert.Equal(OccurrenceError,
                await restarted.ReadOriginalEventAsync(DataOrigin.Codex, "occurrences", "occurrences", id));

        await File.AppendAllLinesAsync(moved, [OccurrenceError]);
        await IngestFileAsync(restarted, moved);
        Assert.Subset((await CheckOccurrencesAsync(restarted, total: 6, errors: 3)).ToHashSet(),
            originalIds.ToHashSet());
    }

    [Fact]
    public async Task ReplacementWithTheSameAgentAndLengthKeepsTheSharedPrefixAndIndexesTheNewTail()
    {
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-replaced.jsonl");
        var replacement = Path.Combine(workspace, "replacement.jsonl");
        var padding = new string(' ', 1024);
        await File.WriteAllLinesAsync(path, [OccurrenceMetadata + padding, OccurrenceError,
            OccurrenceError, OccurrenceError, OccurrenceTokens + padding]);
        await IngestFileAsync(index, path);
        var originalIds = await CheckOccurrencesAsync(index, total: 5, errors: 3);

        // The modified record is outside the checkpoint's head and tail samples.
        await File.WriteAllLinesAsync(replacement, [OccurrenceMetadata + padding, OccurrenceError,
            OccurrenceError.Replace("error", "other"), OccurrenceError, OccurrenceTokens + padding]);
        var originalLength = new FileInfo(path).Length;
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path).AddSeconds(10));
        File.Move(replacement, path, overwrite: true);
        Assert.Equal(originalLength, new FileInfo(path).Length);

        var restarted = await OpenIndexAsync();
        await IngestFileAsync(restarted, path);
        var replacementIds = await CheckOccurrencesAsync(restarted, total: 8, errors: 4);
        Assert.Subset(replacementIds.ToHashSet(), originalIds.ToHashSet());
        await IngestFileAsync(restarted, path);
        Assert.Equal(replacementIds, await CheckOccurrencesAsync(restarted, total: 8, errors: 4));
        Assert.Contains(await Task.WhenAll(originalIds.Select(id =>
            restarted.ReadOriginalEventAsync(DataOrigin.Codex, "occurrences", "occurrences", id))), raw => raw is null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReplayingJournalUpgradesDigestOnlyIndexRowsAndRecoversCollapsedOccurrences(bool move, bool rebuild)
    {
        var index = await OpenIndexAsync();
        var path = Path.Combine(workspace, "rollout-old-format.jsonl");
        var moved = Path.Combine(workspace, "rollout-old-format-moved.jsonl");
        await File.WriteAllLinesAsync(path, [OccurrenceMetadata, OccurrenceError, OccurrenceError, OccurrenceTokens]);
        await IngestFileAsync(index, path);
        var expectedIds = await CheckOccurrencesAsync(index, total: 4, errors: 2);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(workspace, "codex.sqlite")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM Activities WHERE Id IN (
                    SELECT ActivityId FROM Events WHERE SourceType = 'event_msg/error' ORDER BY ByteOffset LIMIT 1);
                DELETE FROM Events WHERE Id = (
                    SELECT Id FROM Events WHERE SourceType = 'event_msg/error' ORDER BY ByteOffset LIMIT 1);
                UPDATE Activities SET Id = 'event:' || substr(Id, -64) WHERE Id LIKE 'event:%';
                UPDATE Events SET Id = substr(Id, -64),
                    ActivityId = CASE WHEN ActivityId LIKE 'event:%' THEN 'event:' || substr(ActivityId, -64)
                        ELSE ActivityId END;
                UPDATE SourcePositions SET Checkpoint = json_remove(Checkpoint, '$.RecordChain',
                    '$.FileCreatedAt', '$.FileWrittenAt', '$.ObservedLength');
                """;
            await command.ExecuteNonQueryAsync();
        }

        Assert.Single(await CheckOccurrencesAsync(index, total: 3, errors: 1));
        if (move)
            File.Move(path, moved);
        var restarted = await OpenIndexAsync();
        if (rebuild)
        {
            var reader = new CodexLogReader(restarted, NullLogger<CodexLogReader>.Instance);
            var source = new CodexLogSource(reader, workspace, TimeSpan.FromSeconds(1),
                NullLogger<CodexLogSource>.Instance);
            source.Configure([workspace], TimeSpan.FromSeconds(1), importArchivedSessions: false);
            var result = await restarted.RebuildCodexAsync("occurrences",
                agents => source.ReplayAsync("occurrences", agents, default), DateTimeOffset.UtcNow);
            Assert.True(result.Applied);
        }
        else
        {
            await IngestFileAsync(restarted, move ? moved : path);
        }
        Assert.Equal(expectedIds, await CheckOccurrencesAsync(restarted, total: 4, errors: 2));
    }

    private static async Task<string[]> CheckOccurrencesAsync(LocalTelemetryIndex index, int total, int errors)
    {
        var page = await index.ListEventsAsync(DataOrigin.Codex, "occurrences", new(), 0, 100);
        Assert.Equal(total, page.TotalCount);
        Assert.Equal(total, page.Events.Select(entry => entry.Id).Distinct().Count());
        var statistics = (await index.ReadSessionStatisticsAsync(DataOrigin.Codex, "occurrences")).Calculate();
        Assert.Equal(errors, statistics.Errors);
        Assert.Equal(6L, statistics.Tokens.Total);
        return page.Events.Where(entry => entry.SourceType == ErrorSourceType)
            .Select(entry => entry.Id).Order().ToArray();
    }

    [Fact]
    public async Task SimulationSharesProjectionAndKeepsRealHistorySeparate()
    {
        var index = await OpenIndexAsync();
        await IngestFileAsync(index, Fixture("Cli/rollout-cli.jsonl"));
        using var ingestion = new TelemetryIngestion(index);
        await ingestion.StartAsync(CancellationToken.None);
        try
        {
            await ingestion.IngestAsync(new SimulationScenario(SimulationScenarioKind.ParallelAgents), CancellationToken.None);
        }
        finally
        {
            await ingestion.StopAsync(CancellationToken.None);
        }

        Assert.Equal("cli-example", Assert.Single(await index.ListSessionsAsync(DataOrigin.Codex)).Id);
        var simulation = Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation));
        var agents = await index.ListAgentsAsync(DataOrigin.Simulation, simulation.Id);
        Assert.Equal(3, agents.Count);
        Assert.Equal(2, agents.Count(agent => agent.ParentId == simulation.Id));
        Assert.Empty(await index.ListAgentsAsync(DataOrigin.Codex, simulation.Id));

        var operations = await index.ListActivitiesAsync(DataOrigin.Simulation, agents.Select(agent => agent.Id).ToArray(),
            long.MinValue, long.MaxValue);
        var search = Assert.Single(operations, op => op.Id == "operation:search");
        var build = Assert.Single(operations, op => op.Id == "operation:build");
        Assert.True(search.StartedAt < build.StartedAt && search.EndedAt > build.StartedAt);

        var codexSessions = await index.ListSessionsAsync(DataOrigin.Codex);
        var codexPath = Fixture("Cli/rollout-cli.jsonl");
        var checkpoint = await index.ReadCheckpointAsync(codexPath);
        await index.ClearSimulationAsync();
        Assert.Empty(await index.ListSessionsAsync(DataOrigin.Simulation));
        Assert.Empty(await index.ListAgentsAsync(DataOrigin.Simulation, simulation.Id));
        Assert.Empty(await index.ListActivitiesAsync(DataOrigin.Simulation,
            agents.Select(agent => agent.Id).ToArray(), long.MinValue, long.MaxValue));
        Assert.Equal(codexSessions, await index.ListSessionsAsync(DataOrigin.Codex));
        Assert.Equal(checkpoint, await index.ReadCheckpointAsync(codexPath));
    }

    [Fact]
    public async Task ProjectsGroupWorktreesAndMigrateExistingIndex()
    {
        var repo = Path.Combine(workspace, "repo");
        var linked = Path.Combine(workspace, "linked");
        var other = Path.Combine(workspace, "other");
        var plain = Path.Combine(workspace, "plain");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(other);
        Directory.CreateDirectory(plain);
        Git(repo, "init");
        Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "--allow-empty", "-m", "initial");
        Git(repo, "worktree", "add", "-b", "linked", linked);
        Git(other, "init");
        var index = await OpenIndexAsync();
        async Task Add(string id, string cwd, DataOrigin origin = DataOrigin.Codex)
        {
            var agent = new AgentIdentity(id, id, null, id, null, null, cwd, null, null);
            await index.CommitAsync(new TelemetryBatch(origin, id, agent,
                [new SourceEvent(new TelemetryEvent(id, "test", EventKind.AgentDiscovered, 1))]));
        }
        await Add("main", repo);
        await Add("linked", Directory.CreateDirectory(Path.Combine(linked, "subdirectory")).FullName);
        await Add("other", other);
        await Add("plain", Path.Combine(plain, "."));
        await Add("sim", repo, DataOrigin.Simulation);
        var rows = await index.ListSessionsAsync(DataOrigin.Codex);
        string? Project(string id) => rows.Single(row => row.Id == id).ProjectId;
        Assert.Equal(Project("main"), Project("linked"));
        Assert.NotEqual(Project("main"), Project("other"));
        Assert.NotEqual(Project("other"), Project("plain"));
        Assert.Equal(linked, rows.Single(row => row.Id == "linked").Worktree);
        Assert.StartsWith("path:", Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation)).ProjectId);

        // Recreate the preceding schema and its per-directory project associations.
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(workspace, "codex.sqlite")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = """
                DROP TABLE Worktrees;
                DROP TABLE ExcludedIdentities;
                DROP INDEX ProjectsByMergeTarget;
                ALTER TABLE Projects DROP COLUMN MergedIntoProjectId;
                ALTER TABLE Projects DROP COLUMN Hidden;
                ALTER TABLE Projects DROP COLUMN Name;
                ALTER TABLE Projects DROP COLUMN RepositoryDirectory;
                DELETE FROM Projects;
                INSERT INTO Projects(Id, WorkingDirectory) SELECT Id, WorkingDirectory FROM Agents WHERE ParentId IS NULL;
                UPDATE Sessions SET ProjectId = RootAgentId;
                DROP INDEX EventsByAgentType;
                DROP INDEX EventsByAgentKind;
                DROP INDEX EventsByAgentCommunication;
                DROP VIEW AgentsWithCurrentStatus;
                ALTER TABLE Agents DROP COLUMN TaskName;
                DROP INDEX OpenWaitsByAgent;
                DROP INDEX FailedActivitiesByAgent;
                DROP INDEX SessionsByProject;
                ALTER TABLE Sessions DROP COLUMN Worktree;
                DROP INDEX EventsByAgentTime;
                CREATE INDEX EventsByAgentTime ON Events(AgentId, ObservedAt);
                ALTER TABLE Events DROP COLUMN ActivityId;
                ALTER TABLE Events DROP COLUMN Description;
                ALTER TABLE Events DROP COLUMN Status;
                ALTER TABLE Events DROP COLUMN ToolName;
                ALTER TABLE Events DROP COLUMN SyntheticJson;
                ALTER TABLE Events DROP COLUMN InputTokens;
                ALTER TABLE Events DROP COLUMN CachedInputTokens;
                ALTER TABLE Events DROP COLUMN OutputTokens;
                ALTER TABLE Events DROP COLUMN ReasoningTokens;
                ALTER TABLE Events DROP COLUMN FileAccesses;
                ALTER TABLE Events DROP COLUMN Communication;
                PRAGMA user_version = 1;
                """;
            await command.ExecuteNonQueryAsync();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        index = await OpenIndexAsync();
        rows = await index.ListSessionsAsync(DataOrigin.Codex);
        Assert.Equal(Project("main"), Project("linked"));
        Assert.NotEqual(Project("main"), Project("other"));
        Assert.NotEqual(Project("other"), Project("plain"));
        Assert.Equal(linked, rows.Single(row => row.Id == "linked").Worktree);
        index = await OpenIndexAsync();
        Assert.Equal(4, (await index.ListSessionsAsync(DataOrigin.Codex)).Count);
        Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation));
    }

    private static void Git(string directory, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private async Task<LocalTelemetryIndex> OpenIndexAsync()
    {
        var index = new LocalTelemetryIndex(Path.Combine(workspace, "codex.sqlite"), Path.Combine(workspace, "simulation.sqlite"));
        await index.InitializeAsync();
        return index;
    }

    private static async Task IngestFileAsync(LocalTelemetryIndex index, string path)
    {
        var reader = new CodexLogReader(index, NullLogger<CodexLogReader>.Instance);
        await foreach (var batch in reader.ReadFileAsync(path, CancellationToken.None))
            await index.CommitAsync(batch);
    }

    private static string Fixture(string relativePath) => Path.Combine(AppContext.BaseDirectory, "Fixtures", relativePath);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(workspace, recursive: true);
    }
}

