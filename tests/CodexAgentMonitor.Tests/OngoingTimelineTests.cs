using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class OngoingTimelineTests
{
    private static readonly AgentIdentity Agent = new("root", "root", null, "Root", null, null, null, null, null);
    private static SourceEvent Event(string id, EventKind kind, long? at, string operation, string? status = null) =>
        new(new(id, "test", kind, at) { OperationId = operation, ActivityKind = ActivityKind.ToolExecution,
            Label = operation, Status = status, StartedAt = kind == EventKind.ToolRequested ? at : null,
            EndedAt = kind == EventKind.ToolResult ? at : null });
    private static Task Commit(LocalTelemetryIndex index, params SourceEvent[] events) =>
        index.CommitAsync(new(DataOrigin.Codex, "test", Agent, events));

    [Fact]
    public async Task QueryUsesOnlyCorrelatedProgressAndReplacesItWithCompletion()
    {
        var dir = Directory.CreateTempSubdirectory("timeline-query-");
        try
        {
            var index = new LocalTelemetryIndex(Path.Combine(dir.FullName, "codex.sqlite"), Path.Combine(dir.FullName, "sim.sqlite"));
            await index.InitializeAsync();
            await Commit(index, Event("a", EventKind.ToolRequested, 1000, "ongoing"),
                Event("b", EventKind.AgentActivity, 8000, "ongoing", "running"),
                Event("c", EventKind.ToolRequested, 1000, "unknown"),
                Event("d", EventKind.AgentActivity, 9000, "other", "running"),
                Event("e", EventKind.ToolRequested, 1000, "untimed"),
                Event("f", EventKind.AgentActivity, 8000, "untimed", "waiting"),
                Event("g", EventKind.ToolResult, null, "untimed"),
                Event("h", EventKind.ToolRequested, 1000, "finished"),
                Event("i", EventKind.ToolResult, 7000, "finished"),
                new(new("point", "test", EventKind.Marker, 6500) { Label = "point" }));
            var rows = await index.ListActivitiesAsync(DataOrigin.Codex, ["root"], 6000, 7500);
            var ongoing = Assert.Single(rows, a => a.Id == "operation:ongoing");
            Assert.Equal(8000, ongoing.ConfirmedThrough);
            Assert.Equal(Confidence.Unknown, ongoing.Confidence);
            Assert.DoesNotContain(rows, a => a.Id is "operation:unknown" or "operation:untimed");
            Assert.Contains(rows, a => a.Id == "operation:finished" && a.Confidence == Confidence.Exact);
            Assert.Contains(rows, a => a.IsPoint);
            Assert.DoesNotContain(await index.ListActivitiesAsync(DataOrigin.Codex, ["root"], 8100, 9000), a => a.Id == ongoing.Id);
            await Commit(index, Event("j", EventKind.ToolResult, 7200, "ongoing"));
            var completed = Assert.Single(await index.ListActivitiesAsync(DataOrigin.Codex, ["root"], 6000, 7500), a => a.Id == ongoing.Id);
            Assert.Null(completed.ConfirmedThrough);
            Assert.Equal(7200, completed.EndedAt);
            Assert.Equal(Confidence.Exact, completed.Confidence);
            Assert.DoesNotContain(await index.ListActivitiesAsync(DataOrigin.Codex, ["root"], 7300, 9000), a => a.Id == ongoing.Id);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    [Fact]
    [Trait("Category", "Browser")]
    public async Task LaterRangeShowsEvidenceAndRefreshesWhenOperationCompletes()
    {
        var dir = Directory.CreateTempSubdirectory("timeline-live-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(dir.FullName, "sessions")).FullName;
            await using var app = new SimulationBrowserTests.MonitorFactory(dir.FullName, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            var index = app.Services.GetRequiredService<LocalTelemetryIndex>();
            await index.SaveTimelinePreferencesAsync(new(DefaultScale: TimelineScale.LastMinute, FollowLive: false));
            await Commit(index, Event("start", EventKind.ToolRequested, 1000, "ongoing"),
                Event("progress", EventKind.AgentActivity, 120000, "ongoing", "running"));
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            await page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" }).GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") }).First.ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "View Activity", Exact = true }).ClickAsync();
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            var operation = timeline.Locator("rect.activity").Filter(new() { Has = page.Locator("title", new() { HasText = "ongoing" }) });
            await Expect(operation).ToHaveCountAsync(1);
            await Expect(operation).ToHaveAttributeAsync("class", new System.Text.RegularExpressions.Regex("unknown"));
            await Expect(operation).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex("N/A.*Unknown"));
            Assert.True(double.Parse((await operation.GetAttributeAsync("width"))!, System.Globalization.CultureInfo.InvariantCulture) > 3);
            await Commit(index, Event("end", EventKind.ToolResult, 100000, "ongoing"));
            await Expect(operation).ToHaveAttributeAsync("class", new System.Text.RegularExpressions.Regex("exact"));
            await Expect(operation).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex("Exact"));
            await page.GotoAsync("about:blank");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }
    [Fact]
    [Trait("Category", "Browser")]
    public async Task ManyOverlappingOperationsRemainReachableWithoutChangingTheTimeRange()
    {
        var dir = Directory.CreateTempSubdirectory("timeline-lanes-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(dir.FullName, "sessions")).FullName;
            await using var app = new SimulationBrowserTests.MonitorFactory(dir.FullName, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            var index = app.Services.GetRequiredService<LocalTelemetryIndex>();
            var events = Enumerable.Range(0, 80).SelectMany(i => new[] {
                Event($"start-{i}", EventKind.ToolRequested, 1000 + i, $"operation-{i:D2}"),
                Event($"end-{i}", EventKind.ToolResult, 10000 + i, $"operation-{i:D2}")
            }).ToArray();
            await Commit(index, events);
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            await page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" }).GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") }).First.ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "View Activity", Exact = true }).ClickAsync();
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            var chart = timeline.Locator(".timeline-scroll");
            var lanePage = timeline.GetByLabel("Lane page for Root");
            await Expect(lanePage).ToHaveAttributeAsync("max", "10");
            await Expect(timeline.Locator("rect.activity")).ToHaveCountAsync(8);
            var first = timeline.Locator("rect.activity").First;
            await Expect(first).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex("operation-00"));
            var range = await chart.GetAttributeAsync("data-from");
            var end = await chart.GetAttributeAsync("data-to");
            await lanePage.FillAsync("10");
            await lanePage.PressAsync("Tab");
            var last = timeline.Locator("rect.activity").Filter(new() { Has = page.Locator("title", new() { HasText = "operation-79" }) });
            await Expect(last).ToBeVisibleAsync();
            var y = double.Parse((await last.GetAttributeAsync("y"))!, System.Globalization.CultureInfo.InvariantCulture);
            var height = double.Parse((await last.GetAttributeAsync("height"))!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(y + height, 0, 64);
            await last.ClickAsync();
            await Expect(page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" }).GetByText("operation-79").First).ToBeVisibleAsync();
            Assert.Equal(range, await chart.GetAttributeAsync("data-from"));
            Assert.Equal(end, await chart.GetAttributeAsync("data-to"));
            await timeline.GetByLabel("Filter operations").SelectOptionAsync("waiting");
            await Expect(timeline.Locator("rect.activity")).ToHaveCountAsync(0);
            await timeline.GetByLabel("Filter operations").SelectOptionAsync("all");
            await Expect(last).ToBeVisibleAsync();
            await lanePage.FillAsync("1");
            await lanePage.PressAsync("Tab");
            await Expect(first).ToBeVisibleAsync();
            await page.GotoAsync("about:blank");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

}
