using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class AgentFilesBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task ShowsOnlyConfirmedFileOperationsAndLoadsRedactedDiffAfterLiveUpdates()
    {
        var workspace = Directory.CreateTempSubdirectory("agent-files-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var source = Path.Combine(logs, "rollout-files.jsonl");
            const long start = 1796119201000;
            const string path = "/example/main.cs";
            var mentionsPath = AgentFilesTests.Completed(new
            {
                type = "CommandExecution", id = "mention", status = "completed", exit_code = 0,
                command = "echo /example/mention-only.cs"
            }, start, start + 1000);
            await File.WriteAllLinesAsync(source,
            [
                """{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"root","cwd":"/example"}}""",
                """{"timestamp":"2026-12-01T10:00:00Z","type":"event_msg","payload":{"type":"task_started","turn_id":"turn-1"}}""",
                mentionsPath
            ]);

            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() =>
                page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            await timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") }).ClickAsync();
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            await inspector.GetByRole(AriaRole.Tab, new() { Name = "Files" }).ClickAsync();
            var files = inspector.GetByRole(AriaRole.Region, new() { Name = "Agent files" });
            await Expect(files).ToContainTextAsync("No confirmed file operations.");

            await File.AppendAllTextAsync(source, AgentFilesTests.Completed(new
            {
                type = "FileChange", id = "edit", status = "completed",
                changes = new Dictionary<string, object>
                {
                    [path] = new { type = "update", unified_diff = "-before\n+password=exampleSecret\n+<script>window.injected = true</script>" }
                }
            }, start + 2000, start + 4000) + "\n");

            var row = files.GetByRole(AriaRole.Row).Filter(new() { HasText = path });
            await Expect(row.GetByRole(AriaRole.Cell, new() { Name = "Write", Exact = true })).ToBeVisibleAsync();
            await Expect(row.GetByRole(AriaRole.Cell, new() { Name = "1", Exact = true })).ToBeVisibleAsync();
            await Expect(files).Not.ToContainTextAsync("mention-only.cs");
            await row.GetByRole(AriaRole.Button, new() { Name = "Changes" }).ClickAsync();
            await files.GetByRole(AriaRole.Button, new() { NameRegex = new("^View change") }).ClickAsync();
            var diff = files.GetByRole(AriaRole.Group, new() { Name = "File change" });
            await Expect(diff).ToContainTextAsync("password=[redacted]");
            await Expect(diff).Not.ToContainTextAsync("exampleSecret");
            await Expect(diff).ToContainTextAsync("<script>window.injected = true</script>");
            await Expect(diff.Locator("script")).ToHaveCountAsync(0);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
