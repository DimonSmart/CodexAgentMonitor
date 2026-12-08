using CodexAgentMonitor.Web;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class TurnDurationBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task SimulationDurationAdvancesPausesAndFinishesAtTurnEnd()
    {
        var workspace = Directory.CreateTempSubdirectory("turn-duration-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString()));
            await page.GetByRole(AriaRole.Button, new() { Name = "Simulation", Exact = true }).ClickAsync();
            var controls = page.GetByRole(AriaRole.Region, new() { Name = "Simulation controls" });
            await controls.GetByLabel("Scenario").SelectOptionAsync("LongWait");
            await controls.GetByRole(AriaRole.Button, new() { Name = "Start", Exact = true }).ClickAsync();
            var duration = page.Locator(".session-summary span").First;
            await Expect(duration).ToContainTextAsync("Duration ≈");
            var initial = await duration.InnerTextAsync();
            await Expect(duration).Not.ToHaveTextAsync(initial);
            await controls.GetByRole(AriaRole.Button, new() { Name = "Pause", Exact = true }).ClickAsync();
            await Expect(controls.GetByRole(AriaRole.Status)).ToHaveTextAsync("Paused");
            await Task.Delay(1200);
            var paused = await duration.InnerTextAsync();
            await Task.Delay(1200);
            Assert.Equal(paused, await duration.InnerTextAsync());
            await controls.GetByLabel("Speed").SelectOptionAsync("X50");
            await controls.GetByRole(AriaRole.Button, new() { Name = "Resume", Exact = true }).ClickAsync();
            await Expect(controls.GetByRole(AriaRole.Status)).ToHaveTextAsync("Completed");
            await Expect(duration).ToHaveTextAsync("Current turn: Duration 33 s");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
