using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class ToolCallBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task SelectedCommandLoadsMaskedDetailsAndReportsMissingOriginal()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-tool-call-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var source = Path.Combine(logs, "rollout-tools.jsonl");
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl");
            var lines = (await File.ReadAllLinesAsync(fixture)).Take(3).ToList();
            const string command = "echo --token 'command-secret' <script>example()</script>";
            lines.Add(JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-01T10:00:01.700Z",
                type = "response_item",
                payload = new { type = "function_call", name = "exec_command", call_id = "same-call",
                    arguments = JsonSerializer.Serialize(new { cmd = command, api_key = "argument-secret" }) }
            }));
            lines.Add(JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-01T10:00:02.500Z",
                type = "response_item",
                payload = new { type = "function_call_output", call_id = "same-call",
                    output = "API_TOKEN=result-secret\nrecorded output\n" + new string('x', 34_000) + "end of output" }
            }));
            lines.Add(JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-01T10:00:03.050Z",
                type = "event_msg",
                payload = new
                {
                    type = "item_completed", turn_id = "turn-cli-1", started_at_ms = 1796119201700, completed_at_ms = 1796119202500,
                    item = new { type = "CommandExecution", id = "same-call", command = new[] { "sh", "-c", command },
                        aggregated_output = "confirmed process output", exit_code = 0, status = "completed" }
                }
            }));
            await File.WriteAllTextAsync(source, string.Join('\n', lines) + "\n");

            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var context = await browser.NewContextAsync(new() { Permissions = ["clipboard-read", "clipboard-write"] });
            var page = await context.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() =>
                page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));

            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            await page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" }).GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") }).First.ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "View Activity", Exact = true }).ClickAsync();
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            var activity = timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Command.*completed") });
            await activity.ClickAsync();
            var arguments = inspector.GetByRole(AriaRole.Group, new() { Name = "Arguments", Exact = true });
            var originalCommand = inspector.GetByRole(AriaRole.Group, new() { Name = "Command", Exact = true });
            var result = inspector.GetByRole(AriaRole.Group, new() { Name = "Result", Exact = true });
            await Expect(arguments.Locator("pre")).ToContainTextAsync("\"api_key\": \"[redacted]\"");
            await Expect(arguments.Locator("pre")).Not.ToContainTextAsync("command-secret");
            await Expect(originalCommand.Locator("pre")).ToContainTextAsync("echo --token [redacted]");
            await Expect(inspector.Locator("script")).ToHaveCountAsync(0);
            await Expect(inspector.GetByText("Confidence", new() { Exact = true }).Locator("+ dd")).ToHaveTextAsync("Exact");
            await Expect(inspector.GetByText("Exit code", new() { Exact = true }).Locator("+ dd")).ToHaveTextAsync("0");
            await Expect(inspector.GetByRole(AriaRole.Group, new() { Name = "Output", Exact = true }).Locator("pre"))
                .ToHaveTextAsync("confirmed process output");
            await Expect(result.Locator("pre")).ToHaveCountAsync(0);

            await inspector.GetByRole(AriaRole.Button, new() { Name = "Load large tool call data" }).ClickAsync();
            await Expect(result.Locator("pre")).ToContainTextAsync("API_TOKEN=[redacted]");
            await Expect(result.Locator("pre")).Not.ToContainTextAsync("result-secret");
            await result.GetByRole(AriaRole.Button, new() { Name = "Next section" }).ClickAsync();
            await Expect(result.Locator("pre")).ToContainTextAsync("end of output");
            foreach (var (group, button, visibleText) in new[]
            {
                (arguments, "Copy arguments", "api_key"),
                (originalCommand, "Copy command", "echo --token"),
                (result, "Copy result", "end of output")
            })
            {
                await group.GetByRole(AriaRole.Button, new() { Name = button }).ClickAsync();
                await Expect(group.GetByRole(AriaRole.Status)).ToContainTextAsync("copied.");
                var clipboard = await page.EvaluateAsync<string>("navigator.clipboard.readText()");
                Assert.Contains(visibleText, clipboard);
                Assert.DoesNotContain("argument-secret", clipboard);
                Assert.DoesNotContain("command-secret", clipboard);
                Assert.DoesNotContain("result-secret", clipboard);
            }

            File.Delete(source);
            var agent = timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") });
            await agent.ClickAsync();
            await activity.ClickAsync();
            await Expect(inspector.GetByText("Original tool call data unavailable.")).ToBeVisibleAsync();
            await Expect(inspector.GetByText("Exit code", new() { Exact = true }).Locator("+ dd")).ToHaveTextAsync("0");
            await Expect(arguments.GetByText("N/A")).ToBeVisibleAsync();
            await Expect(arguments.GetByRole(AriaRole.Button, new() { Name = "Copy arguments" })).ToHaveCountAsync(0);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
