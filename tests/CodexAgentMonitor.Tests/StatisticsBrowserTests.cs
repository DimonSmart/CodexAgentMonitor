using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class StatisticsBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task StatisticsUpdatesDuringPlaybackAndInspectorCanIncludeDescendants()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-statistics-browser-").FullName;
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
            await Button("Statistics").ClickAsync();
            var statistics = page.GetByRole(AriaRole.Region, new() { Name = "Execution statistics" });
            await Expect(Metric(statistics, "Total tokens")).ToHaveTextAsync("0");
            await Expect(Metric(statistics, "Cached input tokens")).ToHaveTextAsync("N/A");

            await Button("Simulation").ClickAsync();
            var controls = page.GetByRole(AriaRole.Region, new() { Name = "Simulation controls" });
            await Button("Start").ClickAsync();
            await Expect(Metric(statistics, "Total tokens")).ToHaveTextAsync("N/A");
            await controls.GetByLabel("Speed").SelectOptionAsync("X50");
            await Expect(controls.GetByRole(AriaRole.Status)).ToHaveTextAsync("Completed");
            await Expect(Metric(statistics, "Agents")).ToHaveTextAsync("3");
            await Expect(Metric(statistics, "Peak active agents")).ToHaveTextAsync("3");
            await Expect(Metric(statistics, "Session duration (observed)")).ToHaveTextAsync("≈ 10 s");
            await Expect(Metric(statistics, "Agent active time")).ToHaveTextAsync("≈ 18 s");
            var aggregateTokens = new System.Text.RegularExpressions.Regex(@"^1[,\.\s]?640$");
            await Expect(Metric(statistics, "Total tokens")).ToHaveTextAsync(aggregateTokens);
            await Button("Project").ClickAsync();
            await Expect(Metric(statistics, "Project observed span")).ToHaveTextAsync("≈ 10 s");

            await Button("Timeline").ClickAsync();
            await Button("Select agent Coordinator").ClickAsync();
            var agent = page.GetByRole(AriaRole.Region, new() { Name = "Agent statistics" });
            await Expect(Metric(agent, "Agents")).ToHaveTextAsync("1");
            await Expect(Metric(agent, "Total tokens")).ToHaveTextAsync("410");
            await Button("Including Subagents").ClickAsync();
            await Expect(Metric(agent, "Agents")).ToHaveTextAsync("3");
            await Expect(Metric(agent, "Total tokens")).ToHaveTextAsync(aggregateTokens);
            await Button("Self").ClickAsync();
            await Expect(Metric(agent, "Total tokens")).ToHaveTextAsync("410");

            await Button("Codex").ClickAsync();
            await Button("Statistics").ClickAsync();
            await Expect(Metric(statistics, "Total tokens")).ToHaveTextAsync("0");
            await Expect(Metric(statistics, "Cached input tokens")).ToHaveTextAsync("N/A");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static ILocator Metric(ILocator scope, string label) =>
        scope.GetByText(label, new() { Exact = true }).Locator("+ dd");
}
