using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class AgentToolsBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task GroupsSortsRefreshesAndOpensCalls()
    {
        var workspace = Directory.CreateTempSubdirectory("agent-tools-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var source = Path.Combine(logs, "rollout-tools.jsonl");
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl");
            var lines = (await File.ReadAllLinesAsync(fixture)).Take(3).ToList();
            string Call(string id, string tool, long start, long end, string status) => JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-01T10:00:04Z", type = "event_msg", payload = new
                {
                    type = "item_completed", started_at_ms = start, completed_at_ms = end,
                    item = new { type = "McpToolCall", id, server = "example", tool, status }
                }
            });
            lines.Add(Call("a", "lookup", 1796119201000, 1796119203000, "completed"));
            lines.Add(Call("b", "lookup", 1796119201000, 1796119202000, "failed"));
            lines.Add(Call("c", "search", 1796119201000, 1796119205000, "completed"));
            await File.WriteAllTextAsync(source, string.Join('\n', lines) + "\n");
            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            await timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") }).ClickAsync();
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            await inspector.GetByRole(AriaRole.Tab, new() { Name = "Tools" }).ClickAsync();
            var tools = inspector.GetByRole(AriaRole.Region, new() { Name = "Agent tools" });
            var server = tools.GetByRole(AriaRole.Button, new() { Name = "example", Exact = true });
            await Expect(server.Locator("xpath=../..")).ToContainTextAsync("3");
            await Expect(server.Locator("xpath=../..")).ToContainTextAsync("7 s");
            await server.ClickAsync();
            var lookup = tools.GetByRole(AriaRole.Button, new() { Name = "lookup" });
            await Expect(lookup.Locator("xpath=../..")).ToContainTextAsync(new System.Text.RegularExpressions.Regex("1[.,]5 s"));
            await Expect(lookup.Locator("xpath=../..")).ToContainTextAsync("1");
            await tools.GetByRole(AriaRole.Button, new() { NameRegex = new("^Calls") }).ClickAsync();
            await tools.GetByRole(AriaRole.Button, new() { NameRegex = new("^Calls") }).ClickAsync();
            await Expect(tools.Locator("tbody tr").Nth(1)).ToContainTextAsync("lookup");
            await File.AppendAllTextAsync(source, Call("d", "lookup", 1796119201000, 1796119202000, "completed") + "\n");
            await Expect(lookup.Locator("xpath=../..")).ToContainTextAsync("4 s", new() { Timeout = 15000 });
            await lookup.ClickAsync();
            await tools.GetByRole(AriaRole.Button, new() { NameRegex = new("operation:a") }).ClickAsync();
            await Expect(inspector.GetByRole(AriaRole.Region, new() { Name = "Tool call details" })).ToBeVisibleAsync();
            await Expect(inspector.GetByText("MCP server", new() { Exact = true }).Locator("+ dd")).ToHaveTextAsync("example");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}

