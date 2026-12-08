using System.Runtime.CompilerServices;
using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class IndexMaintenanceTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("codex-maintenance-").FullName;

    [Fact]
    public async Task ReindexAndRebuildCatchAppendedEventsDuringActiveCollectionWithoutDuplicates()
    {
        var index = await OpenAsync();
        var source = CreateSource(index);
        var journal = Copy("Cli", "rollout-cli.jsonl");
        var unrelated = Copy("Desktop", "rollout-root.jsonl");
        var original = await File.ReadAllTextAsync(journal);
        var unrelatedText = await File.ReadAllTextAsync(unrelated);
        using var ingestion = new TelemetryIngestion(index);
        using var collector = new CodexCollectionService(source, ingestion);
        await ingestion.StartAsync(default);
        await collector.StartAsync(default);
        try
        {
            await WaitForAsync(async () => (await index.ListSessionsAsync(DataOrigin.Codex)).Count == 2);
            var before = (await index.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue)).Count;
            var appended = """
                {"timestamp":"2026-01-02T10:00:00Z","type":"event_msg","payload":{"type":"task_started","turn_id":"tail-turn"}}
                """ + "\n";

            async IAsyncEnumerable<TelemetryBatch> AppendWhileReplaying(IReadOnlySet<string> agents,
                [EnumeratorCancellation] CancellationToken token = default)
            {
                await foreach (var batch in source.ReplayAsync("cli-example", agents, token))
                {
                    if (batch.SourceKey == journal)
                        await File.AppendAllTextAsync(journal, appended, token);
                    yield return batch;
                }
            }

            var selected = await source.RunExclusiveAsync(() => index.RebuildCodexAsync("cli-example",
                agents => AppendWhileReplaying(agents), DateTimeOffset.UtcNow), default);
            Assert.Equal(new IndexRebuildResult(true, 1), selected);
            await WaitForAsync(async () => (await index.ReadCheckpointAsync(journal))?.Offset == new FileInfo(journal).Length);

            var rebuilt = await source.RunExclusiveAsync(() => index.RebuildCodexAsync(null,
                agents => source.ReplayAsync(null, agents, default), DateTimeOffset.UtcNow), default);
            Assert.Equal(new IndexRebuildResult(true, 2), rebuilt);
            var after = await index.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue);
            Assert.Equal(before + 1, after.Count);
            Assert.Single(after, activity => activity.Id == "turn:tail-turn");
            Assert.Equal(original + appended, await File.ReadAllTextAsync(journal));
            Assert.Equal(unrelatedText, await File.ReadAllTextAsync(unrelated));
        }
        finally
        {
            await collector.StopAsync(default);
            await ingestion.StopAsync(default);
        }
    }

    [Fact]
    public async Task ReindexReconstructsTheSelectedProjectionAndRebuildReconstructsTheRest()
    {
        var index = await OpenAsync();
        await IngestAsync(index, Copy("Cli", "rollout-cli.jsonl"));
        await IngestAsync(index, Copy("Desktop", "rollout-root.jsonl"));
        var source = CreateSource(index);
        var cli = await index.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue);
        var desktop = await index.ListActivitiesAsync(DataOrigin.Codex, ["desktop-root"], long.MinValue, long.MaxValue);
        Assert.NotEmpty(cli);
        Assert.NotEmpty(desktop);
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(workspace, "codex.sqlite")}"))
        {
            await db.OpenAsync();
            await using var sql = db.CreateCommand();
            sql.CommandText = "UPDATE Activities SET Label = 'outdated'";
            await sql.ExecuteNonQueryAsync();
        }

        var selected = await index.RebuildCodexAsync("cli-example",
            agents => source.ReplayAsync("cli-example", agents, default), DateTimeOffset.UtcNow);
        Assert.True(selected.Applied);
        Assert.Equal(cli, await index.ListActivitiesAsync(DataOrigin.Codex, ["cli-example"], long.MinValue, long.MaxValue));
        Assert.All(await index.ListActivitiesAsync(DataOrigin.Codex, ["desktop-root"], long.MinValue, long.MaxValue),
            activity => Assert.Equal("outdated", activity.Label));

        var rebuilt = await index.RebuildCodexAsync(null, agents => source.ReplayAsync(null, agents, default),
            DateTimeOffset.UtcNow);
        Assert.True(rebuilt.Applied);
        Assert.Equal(desktop, await index.ListActivitiesAsync(DataOrigin.Codex, ["desktop-root"], long.MinValue, long.MaxValue));
    }

    [Fact]
    public async Task MissingJournalRollsBackRebuildAndDeletedSessionsRemainExcludedAfterMoveAndRestart()
    {
        var index = await OpenAsync();
        var journal = Copy("Cli", "rollout-cli.jsonl");
        var unavailable = Copy("Desktop", "rollout-root.jsonl");
        var simulation = new AgentIdentity("sim", "sim", null, null, null, null, null, null, null);
        await CommitAsync(index, simulation, null, DataOrigin.Simulation);
        await IngestAsync(index, journal);
        await IngestAsync(index, unavailable);
        var original = await File.ReadAllTextAsync(journal);
        var originalSessions = await index.ListSessionsAsync(DataOrigin.Codex);
        var unavailablePath = Path.ChangeExtension(unavailable, ".backup");
        File.Move(unavailable, unavailablePath);

        var source = CreateSource(index);
        var rebuild = await index.RebuildCodexAsync(null, agents => source.ReplayAsync(null, agents, default),
            DateTimeOffset.UtcNow);
        Assert.False(rebuild.Applied);
        Assert.Equal(originalSessions, await index.ListSessionsAsync(DataOrigin.Codex));
        Assert.NotNull(await index.ReadCheckpointAsync(unavailable));

        Assert.Equal(2, await index.DeleteCodexHistoryAsync());
        var moved = Path.Combine(workspace, "rollout-moved.jsonl");
        File.Move(journal, moved);
        File.Move(unavailablePath, unavailable);
        var restarted = await OpenAsync();
        await IngestAsync(restarted, moved);
        await IngestAsync(restarted, unavailable);
        Assert.Empty(await restarted.ListSessionsAsync(DataOrigin.Codex));
        Assert.Equal("sim", Assert.Single(await restarted.ListSessionsAsync(DataOrigin.Simulation)).Id);
        Assert.Equal(original, await File.ReadAllTextAsync(moved));

        var fresh = new AgentIdentity("new", "new", null, null, null, null, null, null, null);
        await CommitAsync(restarted, fresh, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), DataOrigin.Codex);
        Assert.Equal("new", Assert.Single(await restarted.ListSessionsAsync(DataOrigin.Codex)).Id);
    }

    [Fact]
    public async Task RetentionUsesLatestAssociatedActivityAndKeepsUnknownHistory()
    {
        var index = await OpenAsync();
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-10).ToUnixTimeMilliseconds();
        var recent = now.AddHours(-2).ToUnixTimeMilliseconds();
        AgentIdentity Agent(string id, string? session, string? parent = null) =>
            new(id, session, parent, null, null, null, null, null, null);
        await CommitAsync(index, Agent("expired", "expired"), old, DataOrigin.Codex);
        await CommitAsync(index, Agent("with-child", "with-child"), old, DataOrigin.Codex);
        await CommitAsync(index, Agent("child", null, "with-child"), recent, DataOrigin.Codex);
        await CommitAsync(index, Agent("unknown", "unknown"), null, DataOrigin.Codex);
        await CommitAsync(index, Agent("simulation", "simulation"), old, DataOrigin.Simulation);

        Assert.Equal(1, await index.SetHistoryRetentionAsync(1, now));
        Assert.Equal(1, await (await OpenAsync()).ReadHistoryRetentionAsync());
        Assert.Equal(["unknown", "with-child"],
            (await index.ListSessionsAsync(DataOrigin.Codex)).Select(session => session.Id).Order());
        Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation));
        Assert.Equal(1, await index.PruneHistoryAsync(now.AddDays(2)));
        Assert.Equal("unknown", Assert.Single(await index.ListSessionsAsync(DataOrigin.Codex)).Id);
        Assert.Empty(await index.ListActivitiesAsync(DataOrigin.Codex, ["expired", "child"], long.MinValue, long.MaxValue));
        await index.SetHistoryRetentionAsync(null, now);
        Assert.Null(await (await OpenAsync()).ReadHistoryRetentionAsync());
    }

    [Fact]
    public async Task RetentionHidesRediscoveredExpiredHistoryAndAllowsAnAppendedTurn()
    {
        var index = await OpenAsync();
        var journal = Copy("Cli", "rollout-cli.jsonl");
        var now = DateTimeOffset.UtcNow;
        var journalText = (await File.ReadAllTextAsync(journal)).Replace("2026-", "2000-", StringComparison.Ordinal);
        await File.WriteAllTextAsync(journal, journalText);
        await IngestAsync(index, journal);
        Assert.Equal(1, await index.SetHistoryRetentionAsync(1, now));
        Assert.NotNull(await index.ReadCheckpointAsync(journal));
        var moved = Path.Combine(workspace, "rollout-expired.jsonl");
        File.Move(journal, moved);
        await IngestAsync(index, moved);
        Assert.Empty(await index.ListSessionsAsync(DataOrigin.Codex));
        Assert.Equal(1, await index.PruneHistoryAsync(now));
        var appended = $$$"""
            {"timestamp":"{{{now:O}}}","type":"event_msg","payload":{"type":"task_started","turn_id":"recent-turn"}}
            """ + "\n";
        await File.AppendAllTextAsync(moved, appended);
        await IngestAsync(index, moved);
        Assert.Equal("cli-example", Assert.Single(await index.ListSessionsAsync(DataOrigin.Codex)).Id);
        var recent = Assert.Single(await index.ListActivitiesAsync(DataOrigin.Codex,
            ["cli-example"], long.MinValue, long.MaxValue));
        Assert.Equal("turn:recent-turn", recent.Id);
        Assert.Equal(journalText + appended, await File.ReadAllTextAsync(moved));
    }

    private static Task CommitAsync(LocalTelemetryIndex index, AgentIdentity agent, long? at, DataOrigin origin) =>
        index.CommitAsync(new TelemetryBatch(origin, agent.Id, agent,
            [new SourceEvent(new TelemetryEvent(agent.Id, "test", EventKind.Marker, at))]));

    private async Task<LocalTelemetryIndex> OpenAsync()
    {
        var index = new LocalTelemetryIndex(Path.Combine(workspace, "codex.sqlite"), Path.Combine(workspace, "sim.sqlite"));
        await index.InitializeAsync();
        return index;
    }

    private CodexLogReader Reader(LocalTelemetryIndex index) => new(index, NullLogger<CodexLogReader>.Instance);

    private CodexLogSource CreateSource(LocalTelemetryIndex index)
    {
        var interval = TimeSpan.FromMilliseconds(100);
        var source = new CodexLogSource(Reader(index), workspace, interval, NullLogger<CodexLogSource>.Instance);
        source.Configure([workspace], interval, importArchivedSessions: false);
        return source;
    }

    private async Task IngestAsync(LocalTelemetryIndex index, string path)
    {
        await foreach (var batch in Reader(index).ReadFileAsync(path, default))
            await index.CommitAsync(batch);
    }

    private string Copy(string client, string name)
    {
        var path = Path.Combine(workspace, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", client, name), path);
        return path;
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition())
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(workspace, recursive: true);
    }
}
