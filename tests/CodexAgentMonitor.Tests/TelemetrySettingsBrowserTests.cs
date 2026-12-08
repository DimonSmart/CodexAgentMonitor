using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class TelemetrySettingsBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task SettingsApplyToLiveCollectionAndReplayAndResumeAfterHostRestart()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-telemetry-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            var archive = Directory.CreateDirectory(Path.Combine(workspace, "archived_sessions")).FullName;
            var additional = Directory.CreateDirectory(Path.Combine(workspace, "other-logs")).FullName;
            var pending = Path.Combine(workspace, "future-logs");
            var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"));
            await WriteJournalAsync(logs, "standard");
            var archivedJournal = await WriteJournalAsync(archive, "archived");
            var additionalJournal = await WriteJournalAsync(additional, "additional");

            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            var navigation = page.GetByRole(AriaRole.Complementary, new() { Name = "Sessions" });
            ILocator Session(string id) => navigation.GetByRole(AriaRole.Button, new() { NameRegex = new($@"\b{id}\b") });
            ILocator Button(string label) => page.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
            var telemetry = page.GetByRole(AriaRole.Region, new() { Name = "Telemetry" });
            var directories = telemetry.GetByLabel("Additional Codex directories");
            var interval = telemetry.GetByLabel("Reconciliation interval (seconds)");
            var import = telemetry.GetByLabel("Import archived sessions");
            var status = telemetry.GetByRole(AriaRole.Status);
            var eventCount = 0;

            await using (var app = new SimulationBrowserTests.MonitorFactory(workspace, logs))
            {
                app.UseKestrel(0);
                using var client = app.CreateClient();
                await OpenAsync(page, client);
                await Expect(Session("standard")).ToBeVisibleAsync();
                await Expect(Session("archived")).ToHaveCountAsync(0);
                await Expect(Session("additional")).ToHaveCountAsync(0);

                await Button("Settings").ClickAsync();
                await Expect(telemetry.Locator("code")).ToHaveTextAsync(logs);
                await Expect(import).Not.ToBeCheckedAsync();
                await directories.FillAsync("relative-path");
                await Button("Save telemetry settings").ClickAsync();
                await Expect(status).ToHaveTextAsync("Enter a valid absolute path on each line.");

                await directories.FillAsync(additional);
                await interval.FillAsync("3600");
                await Button("Save telemetry settings").ClickAsync();
                await Expect(status).ToHaveTextAsync("Telemetry settings saved.");
                await Expect(Session("additional")).ToBeVisibleAsync();
                await Expect(Session("archived")).ToHaveCountAsync(0);

                await WriteJournalAsync(additional, "live");
                await Expect(Session("live")).ToBeVisibleAsync();
                await Button("Rebuild index").ClickAsync();
                var diagnostics = page.GetByRole(AriaRole.Region, new() { Name = "Diagnostics" }).GetByRole(AriaRole.Status);
                await Expect(diagnostics).ToHaveTextAsync("Index rebuilt. 3 sessions retained.");

                await directories.FillAsync($"{additional}\n{pending}");
                await interval.FillAsync("1");
                await import.CheckAsync();
                await Button("Save telemetry settings").ClickAsync();
                await Expect(Session("archived")).ToBeVisibleAsync();

                Directory.CreateDirectory(pending);
                await WriteJournalAsync(pending, "reconciled");
                await Expect(Session("reconciled")).ToBeVisibleAsync();
                await Button("Rebuild index").ClickAsync();
                await Expect(diagnostics).ToHaveTextAsync("Index rebuilt. 5 sessions retained.");

                var index = app.Services.GetRequiredService<LocalTelemetryIndex>();
                eventCount = (await index.ListEventsAsync(DataOrigin.Codex, "archived", new(), 0, 0)).TotalCount;
                Assert.True(eventCount > 0);
                Assert.Equal(new FileInfo(archivedJournal).Length, (await index.ReadCheckpointAsync(archivedJournal))?.Offset);
                Assert.Equal(fixture.Replace("cli-example", "additional", StringComparison.Ordinal),
                    await File.ReadAllTextAsync(additionalJournal));
                await page.GotoAsync("about:blank");
            }

            var tail = """
                {"timestamp":"2026-12-01T10:01:00Z","type":"event_msg","payload":{"type":"task_started","turn_id":"restarted-turn"}}
                """ + "\n";
            await File.AppendAllTextAsync(archivedJournal, tail);
            await using (var app = new SimulationBrowserTests.MonitorFactory(workspace, logs))
            {
                app.UseKestrel(0);
                using var client = app.CreateClient();
                await OpenAsync(page, client);
                var index = app.Services.GetRequiredService<LocalTelemetryIndex>();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while ((await index.ReadCheckpointAsync(archivedJournal, timeout.Token))?.Offset != new FileInfo(archivedJournal).Length)
                    await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);

                var events = await index.ListEventsAsync(DataOrigin.Codex, "archived", new(), 0, 100);
                Assert.Equal(eventCount + 1, events.TotalCount);
                Assert.Single(events.Events, item => item.TurnId == "restarted-turn");
                Assert.Empty(await index.ListSessionsAsync(DataOrigin.Simulation));
                Assert.Equal(fixture.Replace("cli-example", "archived", StringComparison.Ordinal) + tail,
                    await File.ReadAllTextAsync(archivedJournal));

                await Button("Settings").ClickAsync();
                await Expect(directories).ToHaveValueAsync($"{additional}\n{pending}");
                await Expect(interval).ToHaveValueAsync("1");
                await Expect(import).ToBeCheckedAsync();
                await Button("Simulation").ClickAsync();
                await Button("Settings").ClickAsync();
                await Expect(telemetry).ToHaveCountAsync(0);
                await Expect(Session("archived")).ToHaveCountAsync(0);
                await page.GotoAsync("about:blank");
            }

            async Task<string> WriteJournalAsync(string directory, string id)
            {
                var path = Path.Combine(directory, $"rollout-{id}.jsonl");
                await File.WriteAllTextAsync(path, fixture.Replace("cli-example", id, StringComparison.Ordinal));
                return path;
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static Task OpenAsync(IPage page, HttpClient client) => page.RunAndWaitForWebSocketAsync(() =>
        page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
}
