using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class DashboardBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task CodexWaitUpdatesOpenDashboardAndTimeline()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-live-wait-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var journal = Path.Combine(logs, "rollout-live-wait.jsonl");
            var fixture = await File.ReadAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Desktop", "rollout-waiting.jsonl"));
            await File.WriteAllLinesAsync(journal, fixture.Take(2));
            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            async Task<IPage> OpenPage()
            {
                var page = await browser.NewPageAsync();
                await page.RunAndWaitForWebSocketAsync(() =>
                    page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
                return page;
            }

            var timelinePage = await OpenPage();
            var dashboardPage = await OpenPage();
            var timeline = timelinePage.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            var status = timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Main agent" }).Locator(".agent-details");
            await Expect(status).ToHaveTextAsync("Running");
            await dashboardPage.GetByRole(AriaRole.Button, new() { Name = "Dashboard", Exact = true }).ClickAsync();
            var project = dashboardPage.GetByRole(AriaRole.Region, new() { Name = "Projects dashboard" }).Locator("tbody tr").First;
            var counts = project.GetByRole(AriaRole.Cell);

            async Task AssertCounts(string running, string waiting)
            {
                await Expect(counts.Nth(1)).ToHaveTextAsync(running);
                await Expect(counts.Nth(2)).ToHaveTextAsync(waiting);
            }

            await AssertCounts("1", "0");
            await File.AppendAllLinesAsync(journal, fixture.Skip(2).Take(2));
            await Expect(status).ToHaveTextAsync("Waiting");
            await AssertCounts("0", "1");
            await File.AppendAllLinesAsync(journal, fixture.Skip(4).Take(3));
            await Expect(status).ToHaveTextAsync("Running");
            await AssertCounts("1", "0");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Browser")]
    public async Task DashboardFiltersExpandsAndOpensActiveSession()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-dashboard-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
            await Button("Simulation").ClickAsync();
            await Button("Start").ClickAsync();
            var controls = page.GetByRole(AriaRole.Region, new() { Name = "Simulation controls" });
            await Expect(controls.GetByRole(AriaRole.Status)).ToHaveTextAsync("Running");
            await Button("Pause").ClickAsync();
            await Button("Dashboard").ClickAsync();
            var dashboard = page.GetByRole(AriaRole.Region, new() { Name = "Projects dashboard" });
            await Expect(dashboard.GetByRole(AriaRole.Columnheader)).ToHaveCountAsync(8);
            await Expect(dashboard.GetByText("N/A", new() { Exact = true }).First).ToBeVisibleAsync();
            var project = dashboard.Locator("tbody tr").First;
            await Expect(project).ToBeVisibleAsync();
            await dashboard.GetByLabel("Filter", new() { Exact = true }).FillAsync("no such project");
            await Expect(dashboard.GetByText("No matching projects.")).ToBeVisibleAsync();
            await dashboard.GetByLabel("Filter", new() { Exact = true }).FillAsync("");
            await dashboard.GetByLabel("Sort", new() { Exact = true }).SelectOptionAsync("Running Agents");
            await project.GetByRole(AriaRole.Button).ClickAsync();
            var session = dashboard.Locator(".dashboard-session button").First;
            await Expect(session).ToBeVisibleAsync();
            await session.ClickAsync();
            await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" })).ToBeVisibleAsync();
            await Button("Dashboard").ClickAsync();
            await controls.GetByLabel("Speed").SelectOptionAsync("X50");
            await Button("Resume").ClickAsync();
            await Expect(controls.GetByRole(AriaRole.Status)).ToHaveTextAsync("Completed");
            await Expect(dashboard.Locator("tbody tr").First.Locator("td").Nth(5)).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^1[,\.\s]?640$"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
