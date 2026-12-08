using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class IndexMaintenanceBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task SettingsExposeMaintenanceResultsAndRequireDeletionConfirmation()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-maintenance-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var journal = Path.Combine(logs, "rollout-cli.jsonl");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"), journal);
            await File.AppendAllTextAsync(journal, "{\"timestamp\":\"2026-12-01T10:01:00Z\",\"type\":\"secret-example-type\",\"payload\":{}}\n");
            var original = await File.ReadAllTextAsync(journal);
            await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() =>
                page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));

            var navigation = page.GetByRole(AriaRole.Complementary, new() { Name = "Sessions" });
            var session = navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("cli-example") });
            await Expect(session).ToBeVisibleAsync();
            ILocator Button(string label) => page.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
            await Button("Settings").ClickAsync();
            var diagnostics = page.GetByRole(AriaRole.Region, new() { Name = "Diagnostics" });
            var status = diagnostics.GetByRole(AriaRole.Status);
            await Expect(diagnostics.GetByRole(AriaRole.Table, new() { Name = "Unknown event types (up to 100)" })).ToBeVisibleAsync();
            await Expect(diagnostics).Not.ToContainTextAsync("secret-example-type");
            await Button("Reindex selected session").ClickAsync();
            await Expect(status).ToHaveTextAsync("The selected session was reindexed.");
            await Button("Rebuild index").ClickAsync();
            await Expect(status).ToHaveTextAsync("Index rebuilt. 1 session retained.");
            await diagnostics.GetByLabel("Days").FillAsync("36500");
            await Button("Save retention").ClickAsync();
            await Expect(status).ToHaveTextAsync("History retention saved. Removed 0 sessions.");

            await Button("Delete Codex monitoring data").ClickAsync();
            await Button("Cancel").ClickAsync();
            await Expect(session).ToBeVisibleAsync();
            await Button("Delete Codex monitoring data").ClickAsync();
            await Button("Confirm deletion").ClickAsync();
            await Expect(status).ToHaveTextAsync("Codex monitoring data deleted. Removed 1 session.");
            await Expect(session).ToHaveCountAsync(0);
            await Button("Rebuild index").ClickAsync();
            await Expect(status).ToHaveTextAsync("Index rebuilt. 0 sessions retained.");
            await Expect(session).ToHaveCountAsync(0);
            Assert.Equal(original, await File.ReadAllTextAsync(journal));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }
}
