using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class TimelineMarkersBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task OverviewContainsOnlyExecutionSpansAndDrillsIntoOperations()
    {
        var directory = Directory.CreateTempSubdirectory("execution-overview-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(directory.FullName, "sessions")).FullName;
            await using var app = new SimulationBrowserTests.MonitorFactory(directory.FullName, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            await page.GetByRole(AriaRole.Button, new() { Name = "Simulation", Exact = true }).ClickAsync();
            var controls = page.GetByRole(AriaRole.Region, new() { Name = "Simulation controls" });
            await controls.GetByLabel("Scenario").SelectOptionAsync("ExecutionOverview");
            await controls.GetByLabel("Speed").SelectOptionAsync("X50");
            await controls.GetByRole(AriaRole.Button, new() { Name = "Start", Exact = true }).ClickAsync();
            await Expect(controls.GetByRole(AriaRole.Status)).ToHaveTextAsync("Completed");
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" });
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Expand Inspector" })).ToBeVisibleAsync();
            await Expect(timeline.GetByLabel("Execution scope")).ToHaveValueAsync("turn");
            await timeline.GetByLabel("Execution scope").SelectOptionAsync("session");
            await Expect(timeline.Locator(".execution-row")).ToHaveCountAsync(4);
            var reviewer = timeline.Locator(".execution-row").Filter(new() { Has = timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Reviewer", Exact = true }) });
            await Expect(reviewer.Locator(".execution-span")).ToHaveCountAsync(2);
            await Expect(timeline.Locator(".timeline-marker, .lane-pages, rect.activity")).ToHaveCountAsync(0);
            await Expect(timeline.Locator(".execution-wait")).ToHaveCountAsync(1);

            var builder = timeline.Locator(".execution-row").Filter(new() { Has = timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Builder", Exact = true }) });
            await Expect(builder.Locator(".execution-bar.failed")).ToHaveCountAsync(0);
            var branch = builder.GetByRole(AriaRole.Button, new() { Name = "Toggle agent branch" });
            var verifier = timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Verifier", Exact = true });
            await Expect(branch).ToHaveAttributeAsync("aria-expanded", "false");
            await Expect(verifier).ToHaveCountAsync(0);
            await branch.ClickAsync();
            await Expect(branch).ToHaveAttributeAsync("aria-expanded", "true");
            await Expect(verifier).ToBeVisibleAsync();
            await Expect(timeline.Locator(".execution-row")).ToHaveCountAsync(5);
            await Expect(timeline.Locator(".execution-bar.failed")).ToHaveCountAsync(1);
            await branch.ClickAsync();
            await Expect(verifier).ToHaveCountAsync(0);
            await branch.ClickAsync();
            await Expect(verifier).ToBeVisibleAsync();
            var span = reviewer.Locator(".execution-span").First;
            await span.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Execution" })).ToBeVisibleAsync();
            await Expect(inspector.GetByText("Review the implementation", new() { Exact = true })).ToBeVisibleAsync();
            await timeline.GetByRole(AriaRole.Button, new() { Name = "Zoom in" }).ClickAsync();
            var chart = timeline.Locator(".timeline-scroll");
            var from = await chart.GetAttributeAsync("data-from");
            var to = await chart.GetAttributeAsync("data-to");
            await inspector.GetByRole(AriaRole.Button, new() { Name = "Inspect Execution" }).ClickAsync();
            var activity = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            await Expect(activity).ToBeVisibleAsync();
            await Expect(timeline).ToBeHiddenAsync();
            await activity.Locator("rect.activity").First.ClickAsync();
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Activity" })).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Back to Agent Execution" }).ClickAsync();
            await Expect(timeline).ToBeVisibleAsync();
            Assert.Equal(from, await chart.GetAttributeAsync("data-from"));
            Assert.Equal(to, await chart.GetAttributeAsync("data-to"));
            await Expect(verifier).ToBeVisibleAsync();
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Execution" })).ToBeVisibleAsync();
            await page.GotoAsync("about:blank");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
