using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class EventsBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task EventsSearchInspectAndNavigateWithLiveAndUnavailableOriginals()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-events-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var source = Path.Combine(logs, "rollout-events.jsonl");
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl");
            var largeJournal = Enumerable.Range(1, 2000).Select(index => JsonSerializer.Serialize(new
            {
                timestamp = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero).AddSeconds(index),
                type = "test_event",
                payload = new { type = "bulk", index }
            }));
            await File.WriteAllTextAsync(source, string.Join('\n', (await File.ReadAllLinesAsync(fixture)).Concat(largeJournal)) + "\n");
            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var context = await browser.NewContextAsync(new() { Permissions = ["clipboard-read", "clipboard-write"] });
            var page = await context.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() =>
                page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));

            var sessions = page.GetByRole(AriaRole.Complementary, new() { Name = "Sessions" });
            await Expect(sessions.GetByRole(AriaRole.Button, new() { NameRegex = new("cli-example") })).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Events", Exact = true }).ClickAsync();
            var events = page.GetByRole(AriaRole.Region, new() { Name = "Session events" });
            var inspect = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            var scroll = events.Locator(".event-table-scroll");
            var rows = events.Locator(".event-row");
            await Expect(rows.First).ToBeVisibleAsync();
            Assert.InRange(await rows.CountAsync(), 1, 80);
            await scroll.EvaluateAsync("element => { element.scrollTop = element.scrollHeight }");
            await Expect(rows.First).ToContainTextAsync("test_event/bulk");
            Assert.InRange(await rows.CountAsync(), 1, 80);

            await events.GetByLabel("Agent", new() { Exact = true }).SelectOptionAsync("cli-example");
            await events.GetByLabel("Tool", new() { Exact = true }).SelectOptionAsync("exec_command");
            await Expect(rows).ToHaveCountAsync(2);
            await events.GetByLabel("Event type", new() { Exact = true }).SelectOptionAsync("response_item/function_call");
            await Expect(rows).ToHaveCountAsync(1);
            await rows.GetByRole(AriaRole.Button).ClickAsync();
            await Expect(inspect.GetByRole(AriaRole.Heading, new() { Name = "Event", Exact = true })).ToBeVisibleAsync();
            await inspect.GetByRole(AriaRole.Button, new() { Name = "Show on Timeline" }).ClickAsync();
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            await Expect(timeline.Locator("rect.selected")).ToHaveAccessibleNameAsync(new System.Text.RegularExpressions.Regex("exec_command"));
            await Expect(inspect.GetByRole(AriaRole.Heading, new() { Name = "Activity" })).ToBeVisibleAsync();

            await page.GetByRole(AriaRole.Button, new() { Name = "Events", Exact = true }).ClickAsync();
            var search = events.GetByRole(AriaRole.Searchbox, new() { Name = "Search events" });
            await search.FillAsync("new_call");
            await search.PressAsync("Tab");
            await Expect(events.GetByText("No events match these filters.")).ToBeVisibleAsync();
            var request = new
            {
                timestamp = "2026-12-01T13:00:00Z",
                type = "response_item",
                payload = new { type = "function_call", name = "exec_command", call_id = "new_call",
                    arguments = JsonSerializer.Serialize(new { password = "secret-value", cmd = "TEST_TOKEN=another-secret echo <script>example()</script>" }) }
            };
            await File.AppendAllTextAsync(source, JsonSerializer.Serialize(request) + "\n");
            await Expect(rows).ToHaveCountAsync(1);
            await rows.GetByRole(AriaRole.Button).ClickAsync();
            await inspect.GetByRole(AriaRole.Button, new() { Name = "View original event" }).ClickAsync();
            var original = inspect.Locator("pre");
            await Expect(original).ToContainTextAsync("redacted");
            await Expect(original).Not.ToContainTextAsync("secret-value");
            await Expect(original).Not.ToContainTextAsync("another-secret");
            await Expect(inspect.Locator("script")).ToHaveCountAsync(0);
            await inspect.GetByRole(AriaRole.Button, new() { Name = "Copy event" }).ClickAsync();
            await Expect(inspect.GetByRole(AriaRole.Status)).ToHaveTextAsync("Event copied.");
            var clipboard = await page.EvaluateAsync<string>("navigator.clipboard.readText()");
            Assert.Contains("new_call", clipboard);
            Assert.DoesNotContain("secret-value", clipboard);
            Assert.DoesNotContain("another-secret", clipboard);

            await search.FillAsync("call_cli_a");
            await search.PressAsync("Tab");
            await Expect(rows).ToHaveCountAsync(2);
            File.Delete(source);
            await rows.First.GetByRole(AriaRole.Button).ClickAsync();
            await inspect.GetByRole(AriaRole.Button, new() { Name = "View original event" }).ClickAsync();
            await Expect(inspect.GetByRole(AriaRole.Status)).ToHaveTextAsync("Original event unavailable.");
            await Expect(inspect.GetByRole(AriaRole.Button, new() { Name = "Copy event" })).ToHaveCountAsync(0);
            await page.GetByRole(AriaRole.Button, new() { Name = "Simulation", Exact = true }).ClickAsync();
            await Expect(events).ToHaveCountAsync(0);
            await Expect(sessions.GetByText("No simulations yet.")).ToBeVisibleAsync();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
