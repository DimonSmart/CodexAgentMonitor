using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexAgentMonitor.Tests;

public sealed class EventsIndexTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("codex-events-index-").FullName;

    [Fact]
    public async Task FiltersAreSessionScopedAndToolResultsUseTheirMatchedCall()
    {
        var index = await OpenAsync();
        await IngestAsync(index, Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"));
        foreach (var name in new[] { "rollout-nested.jsonl", "rollout-worker.jsonl", "rollout-root.jsonl" })
            await IngestAsync(index, Path.Combine(AppContext.BaseDirectory, "Fixtures", "Desktop", name));

        var tools = await index.ListEventsAsync(DataOrigin.Codex, "cli-example", new(ToolName: "exec_command"), 0, 20);
        Assert.Equal(2, tools.TotalCount);
        Assert.Collection(tools.Events, entry => Assert.Equal(EventKind.ToolRequested, entry.Kind), entry =>
        {
            Assert.Equal(EventKind.ToolResult, entry.Kind);
            Assert.Equal("operation:call_cli_a", entry.ActivityId);
            Assert.Equal(800, entry.Duration);
            Assert.False(entry.ExactDuration);
        });

        var options = await index.ListEventFilterOptionsAsync(DataOrigin.Codex, "cli-example");
        Assert.Equal(["exec_command"], options.ToolNames);
        Assert.Contains("response_item/function_call_output", options.SourceTypes);
        var matching = await index.ListEventsAsync(DataOrigin.Codex, "cli-example",
            new(AgentId: "cli-example", SourceType: "response_item/function_call_output", Search: "EXEC_COMMAND"), 0, 1);
        Assert.Equal(tools.Events[1], Assert.Single(matching.Events));
        Assert.Null(await index.GetEventAsync(DataOrigin.Codex, "desktop-root", "cli-example", tools.Events[0].Id));
        var descendant = await index.ListEventsAsync(DataOrigin.Codex, "desktop-root",
            new(AgentId: "desktop-worker", Search: "scout"), 0, 20);
        Assert.NotEmpty(descendant.Events);
        Assert.All(descendant.Events, entry => Assert.Equal("desktop-worker", entry.AgentId));
        var tokens = await index.ListEventsAsync(DataOrigin.Codex, "cli-example", new(SourceType: "token_usage_record"), 0, 1);
        var token = Assert.Single(tokens.Events);
        Assert.Equal(0, token.TotalTokens);
        Assert.False(token.CanShowOnTimeline);
    }

    [Fact]
    public async Task LargeOutOfOrderJournalReturnsStablePagesAndIsolatesOrigins()
    {
        const int size = 20_000;
        var index = await OpenAsync();
        var root = new AgentIdentity("root", "session", null, "Root", null, null, null, null, null);
        var child = root with { Id = "child", Name = "Child", SessionId = null, ParentId = root.Id };
        var all = Enumerable.Range(1, size).Reverse().ToArray();
        foreach (var unit in new[] { root, child })
        {
            foreach (var batch in all.Where(number => (number % 2 == 0) == (unit == root)).Chunk(256))
            {
                var events = batch.Select(number => new SourceEvent(new TelemetryEvent(
                    $"event-{number:D5}", "test", EventKind.Unknown, number / 4))).ToArray();
                await index.CommitAsync(new TelemetryBatch(DataOrigin.Simulation, "simulation", unit, events));
            }
        }
        await index.CommitAsync(new TelemetryBatch(DataOrigin.Simulation, "simulation", root,
            [new SourceEvent(new TelemetryEvent("unknown-time", "test", EventKind.Unknown, null))]));

        var first = await index.ListEventsAsync(DataOrigin.Simulation, "session", new(), 0, 20);
        var last = await index.ListEventsAsync(DataOrigin.Simulation, "session", new(), size - 20, 40);
        Assert.Equal(size + 1, first.TotalCount);
        Assert.Equal(size + 1, last.TotalCount);
        Assert.Equal("event-00001", first.Events[0].Id);
        Assert.Equal(20, first.Events.Count);
        Assert.Equal(20, first.Events.Select(entry => entry.Id).Distinct().Count());
        Assert.Equal(first.Events.OrderBy(entry => entry.ObservedAt).ThenBy(entry => entry.AgentId, StringComparer.Ordinal)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal), first.Events);
        Assert.Equal("unknown-time", last.Events[^1].Id);
        Assert.Equal(21, last.Events.Count);
        Assert.Contains("unknown-time",
            await index.ReadOriginalEventAsync(DataOrigin.Simulation, "session", root.Id, "unknown-time"));
        Assert.Equal(0, (await index.ListEventsAsync(DataOrigin.Codex, "session", new(), 0, 20)).TotalCount);
    }

    [Fact]
    public async Task OriginalIsVerifiedWhenSourceChangesAndRemainsQueryableWhenDeleted()
    {
        var index = await OpenAsync();
        var source = Path.Combine(workspace, "rollout-live.jsonl");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"), source);
        await IngestAsync(index, source);
        var page = await index.ListEventsAsync(DataOrigin.Codex, "cli-example", new(SourceType: "response_item/function_call"), 0, 1);
        var entry = Assert.Single(page.Events);
        Assert.True(entry.HasOriginal);
        Assert.Contains("echo example",
            await index.ReadOriginalEventAsync(DataOrigin.Codex, "cli-example", entry.AgentId, entry.Id));

        var original = await File.ReadAllTextAsync(source);
        await File.WriteAllTextAsync(source, original.Replace("echo example", "echo changed", StringComparison.Ordinal));
        Assert.Null(await index.ReadOriginalEventAsync(DataOrigin.Codex, "cli-example", entry.AgentId, entry.Id));
        File.Delete(source);
        Assert.Null(await index.ReadOriginalEventAsync(DataOrigin.Codex, "cli-example", entry.AgentId, entry.Id));
        Assert.Equal(entry, await index.GetEventAsync(DataOrigin.Codex, "cli-example", entry.AgentId, entry.Id));
    }

    [Fact]
    public async Task ActivityOriginalsJoinOnlyMatchedSourcesWithinSessionAndOrigin()
    {
        var index = await OpenAsync();
        await IngestAsync(index, Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"));
        foreach (var name in new[] { "rollout-root.jsonl", "rollout-worker.jsonl" })
            await IngestAsync(index, Path.Combine(AppContext.BaseDirectory, "Fixtures", "Desktop", name));

        var cli = await index.ReadActivityOriginalsAsync(DataOrigin.Codex, "cli-example", "cli-example",
            "operation:call_cli_a", includeLarge: false);
        Assert.Collection(cli, call =>
        {
            Assert.False(call.Deferred);
            Assert.Equal("echo example", CodexToolPayload.Parse(Assert.IsType<string>(call.Json))?.Command);
        }, output =>
        {
            Assert.False(output.Deferred);
            Assert.Equal("example", CodexToolPayload.Parse(Assert.IsType<string>(output.Json))?.Result);
        });

        const string workerCommand = "operation:command-worker";
        var desktop = await index.ReadActivityOriginalsAsync(DataOrigin.Codex, "desktop-root", "desktop-worker",
            workerCommand, includeLarge: true);
        var typed = CodexToolPayload.Parse(Assert.IsType<string>(Assert.Single(desktop).Json));
        Assert.Equal("echo example", typed?.Command);
        Assert.Equal("example", typed?.Output);
        Assert.Null(typed?.Error);
        Assert.Empty(await index.ReadActivityOriginalsAsync(DataOrigin.Codex, "cli-example", "desktop-worker",
            workerCommand, includeLarge: true));
        Assert.Empty(await index.ReadActivityOriginalsAsync(DataOrigin.Simulation, "desktop-root", "desktop-worker",
            workerCommand, includeLarge: true));
    }

    [Fact]
    public void TypedMcpErrorUsesOnlyRecordedErrorContent()
    {
        const string json = """
            {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"McpToolCall","server":"example",
            "tool":"lookup","arguments":{"value":0},"status":"failed","result":{"isError":true,"content":[
            {"type":"text","text":"The lookup failed."}]}}}}
            """;
        var call = Assert.IsType<CodexToolPayload>(CodexToolPayload.Parse(json));
        Assert.Equal("example", call.Server);
        Assert.Equal("lookup", call.Tool);
        Assert.Equal("{\"value\":0}", call.Arguments);
        Assert.Equal("The lookup failed.", call.Error);
        Assert.Null(call.Command);
        Assert.Null(call.Output);
        Assert.Null(CodexToolPayload.Parse(json.Replace("true", "false", StringComparison.Ordinal))?.Error);
    }

    private async Task<LocalTelemetryIndex> OpenAsync()
    {
        var index = new LocalTelemetryIndex(Path.Combine(workspace, "codex.db"), Path.Combine(workspace, "simulation.db"));
        await index.InitializeAsync();
        return index;
    }

    private static async Task IngestAsync(LocalTelemetryIndex index, string path)
    {
        var reader = new CodexLogReader(index, NullLogger<CodexLogReader>.Instance);
        await foreach (var batch in reader.ReadFileAsync(path, CancellationToken.None))
            await index.CommitAsync(batch);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(workspace, recursive: true);
    }
}
