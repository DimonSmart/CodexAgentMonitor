using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class ExecutionWarningsBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task SavesThresholdAndShowsLiveSimulationWarningsInWorkspaceAndStatistics()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-warnings-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"),
                Path.Combine(logs, "rollout-cli.jsonl"));
            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() =>
                page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));

            ILocator Button(string label) => page.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
            var threshold = page.GetByLabel("Subagent wait duration (seconds)");
            await Button("Settings").ClickAsync();
            await threshold.FillAsync("0");
            await Button("Save warning thresholds").ClickAsync();
            await Expect(page.GetByText("Enter positive whole numbers", new() { Exact = false })).ToBeVisibleAsync();
            await threshold.FillAsync("3");
            await Button("Save warning thresholds").ClickAsync();
            await Expect(page.GetByText("Warning thresholds saved.", new() { Exact = true })).ToBeVisibleAsync();

            await Button("Simulation").ClickAsync();
            var controls = page.GetByRole(AriaRole.Region, new() { Name = "Simulation controls" });
            await controls.GetByLabel("Scenario").SelectOptionAsync("LongWait");
            await controls.GetByLabel("Speed").SelectOptionAsync("X50");
            await Button("Start").ClickAsync();
            await Button("Show telemetry warnings").ClickAsync();
            var warnings = page.GetByRole(AriaRole.Region, new() { Name = "Telemetry warnings" });
            await warnings.Locator("summary").ClickAsync();
            await Expect(warnings.GetByText("Long subagent wait", new() { Exact = false })).ToBeVisibleAsync();
            await Button("Statistics").ClickAsync();
            var statistics = page.GetByRole(AriaRole.Region, new() { Name = "Execution statistics" });
            await Expect(statistics.GetByText("Long subagent wait", new() { Exact = false })).ToBeVisibleAsync();
            await Button("Project").ClickAsync();
            await Expect(statistics.GetByText("Long subagent wait", new() { Exact = false })).ToBeVisibleAsync();

            await Button("Dashboard").ClickAsync();
            var dashboard = page.GetByRole(AriaRole.Region, new() { Name = "Projects dashboard" });
            var dashboardWarnings = dashboard.GetByRole(AriaRole.Region, new() { Name = "Telemetry warnings" });
            await dashboardWarnings.Locator("summary").ClickAsync();
            await Expect(dashboard.GetByText("Long subagent wait", new() { Exact = false })).ToBeVisibleAsync();

            await Button("Codex").ClickAsync();
            await Expect(dashboard.GetByText("Long subagent wait", new() { Exact = false })).ToHaveCountAsync(0);
            var sessions = page.GetByRole(AriaRole.Complementary, new() { Name = "Sessions" });
            await sessions.GetByLabel("Show completed").CheckAsync();
            await sessions.Locator(".session-link").ClickAsync();
            await Button("Statistics").ClickAsync();
            await Expect(statistics.GetByText("Long subagent wait", new() { Exact = false })).ToHaveCountAsync(0);

            await Button("Simulation").ClickAsync();
            await Button("Dashboard").ClickAsync();
            await Expect(dashboardWarnings).ToHaveCountAsync(1);
            await controls.GetByRole(AriaRole.Button, new() { Name = "Reset", Exact = true }).ClickAsync();
            await Expect(dashboardWarnings).ToHaveCountAsync(0);

            await page.RunAndWaitForWebSocketAsync(() =>
                page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            await Button("Settings").ClickAsync();
            await Expect(threshold).ToHaveValueAsync("3");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
