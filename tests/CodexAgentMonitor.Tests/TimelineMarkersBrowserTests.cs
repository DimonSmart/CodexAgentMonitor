using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class TimelineMarkersBrowserTests
{
    [Theory]
    [InlineData("ParallelAgents")]
    [InlineData("NestedAgents")]
    [Trait("Category", "Browser")]
    public async Task ObservedMarkersAndTreeOpenDetails(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory("timeline-markers-");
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
            await controls.GetByLabel("Scenario").SelectOptionAsync(scenario);
            await controls.GetByLabel("Speed").SelectOptionAsync("X50");
            await controls.GetByRole(AriaRole.Button, new() { Name = "Start", Exact = true }).ClickAsync();
            await Expect(controls.GetByRole(AriaRole.Status)).ToHaveTextAsync("Completed");
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            await Expect(timeline.Locator(".tree-line").First).ToBeVisibleAsync();
            var completion = timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Task completed") }).First;
            await Expect(completion).ToBeVisibleAsync();
            await completion.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Event" })).ToBeVisibleAsync();
            await Expect(inspector.GetByText("TurnCompleted", new() { Exact = true })).ToBeVisibleAsync();
            var interval = timeline.Locator("rect.activity").First;
            await Expect(interval).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex("Agent: .*Nested operations: N/A"));
            if (scenario == "ParallelAgents")
                await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Task assignment") })).ToHaveCountAsync(1);
            else
                await Expect(timeline.Locator(".timeline-row").Filter(new() { HasText = "Verifier" }).Locator(".tree-line")).ToHaveCountAsync(3);
            await page.GotoAsync("about:blank");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
