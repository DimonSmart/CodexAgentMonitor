using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class CommunicationBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task SelectionFocusesAnOpenTimelineAndReceivesRedactedLiveResults()
    {
        var workspace = Directory.CreateTempSubdirectory("communication-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var source = Path.Combine(logs, "rollout-root.jsonl");
            await File.WriteAllLinesAsync(source,
            [
                """{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"root","cwd":"/example","agent_path":"/root"}}""",
                """{"timestamp":"2026-12-01T10:00:01Z","type":"event_msg","payload":{"type":"task_started","turn_id":"root-turn"}}"""
            ]);

            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() =>
                page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            var overview = page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" });
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            var communication = inspector.GetByRole(AriaRole.Region, new() { Name = "Communication" });
            await page.GetByRole(AriaRole.Button, new() { Name = "Expand Inspector" }).ClickAsync();
            await Expect(communication).ToContainTextAsync("No recorded agent interactions.");

            await overview.GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") }).ClickAsync();
            await inspector.GetByRole(AriaRole.Tab, new() { Name = "Communication" }).ClickAsync();
            await File.AppendAllTextAsync(source, """
                {"timestamp":"2026-12-01T10:01:00Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"followup_task","call_id":"request","arguments":"{\"target\":\"/root/worker\",\"message\":\"Review the build; password=secretExample\"}"}}
                """ + "\n");
            await communication.GetByRole(AriaRole.Button, new() { NameRegex = new("^Task assignment") }).ClickAsync();
            var scroll = timeline.Locator(".timeline-scroll");
            var at = DateTimeOffset.Parse("2026-12-01T10:01:00Z").ToUnixTimeMilliseconds();
            await Expect(scroll).ToHaveAttributeAsync("data-from", (at - 500).ToString());
            await Expect(timeline.Locator("rect.selected")).ToHaveCountAsync(1);
            var task = communication.GetByRole(AriaRole.Group, new() { Name = "Task", Exact = true });
            await Expect(task).ToContainTextAsync("Review the build; password=[redacted]");
            var result = communication.GetByRole(AriaRole.Group, new() { Name = "Result", Exact = true });
            await Expect(result).ToContainTextAsync("N/A");

            await File.AppendAllTextAsync(source, """
                {"timestamp":"2026-12-01T10:01:02Z","type":"response_item","payload":{"type":"function_call_output","call_id":"request","output":"<script>window.injected = true</script> password=anotherSecret"}}
                """ + "\n");
            await Expect(result).ToContainTextAsync("<script>window.injected = true</script> password=[redacted]");
            await Expect(communication).Not.ToContainTextAsync("secretExample");
            await Expect(communication).Not.ToContainTextAsync("anotherSecret");
            await Expect(result.Locator("script")).ToHaveCountAsync(0);
            await Expect(scroll).ToHaveAttributeAsync("data-from", (at - 500).ToString());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
