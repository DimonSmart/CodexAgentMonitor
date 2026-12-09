using Microsoft.Playwright;
using Microsoft.Extensions.DependencyInjection;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class TimelinePreferencesBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task CompletedSettingKeepsIdleAgentVisibleThroughReactivation()
    {
        var directory = Directory.CreateTempSubdirectory("timeline-idle-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(directory.FullName, "sessions")).FullName;
            await using var app = new SimulationBrowserTests.MonitorFactory(directory.FullName, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            var index = app.Services.GetRequiredService<LocalTelemetryIndex>();
            var root = new AgentIdentity("root", "root", null, "Idle agent", null, null, null, null, null);
            var child = new AgentIdentity("child", "root", "root", "Completed agent", null, null, null, null, null);
            async Task Commit(AgentIdentity agent, string id, EventKind kind, long time) =>
                await index.CommitAsync(new(DataOrigin.Codex, agent.Id, agent,
                    [new(new(id, "test", kind, time) { TurnId = id })]));
            await Commit(root, "start", EventKind.TurnStarted, 1000);
            await Commit(root, "idle", EventKind.TurnCompleted, 2000);
            await Commit(child, "child-start", EventKind.TurnStarted, 1000);
            await using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(directory.FullName, "codex.sqlite")}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = $"UPDATE Agents SET Status = {(int)AgentStatus.Completed} WHERE Id = 'child'";
                await command.ExecuteNonQueryAsync();
            }
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" });
            var idle = timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Idle agent", Exact = true });
            var completed = timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Completed agent", Exact = true });
            await Expect(idle.Locator(".agent-details")).ToHaveTextAsync("Idle");
            await Expect(completed).ToBeVisibleAsync();
            await Button("Settings").ClickAsync();
            var settings = page.GetByRole(AriaRole.Region, new() { Name = "Timeline settings" });
            await settings.GetByLabel("Show completed agents").UncheckAsync();
            await Button("Save timeline settings").ClickAsync();
            await Button("Settings").ClickAsync();
            await Expect(idle).ToBeVisibleAsync();
            await Expect(completed).ToHaveCountAsync(0);
            await Commit(root, "reactivated", EventKind.TurnStarted, 3000);
            await Expect(idle.Locator(".agent-details")).ToHaveTextAsync("Running");
            await Expect(completed).ToHaveCountAsync(0);
            await Button("Settings").ClickAsync();
            await settings.GetByLabel("Show completed agents").CheckAsync();
            await Button("Save timeline settings").ClickAsync();
            await Button("Settings").ClickAsync();
            await Expect(idle).ToBeVisibleAsync();
            await Expect(completed).ToBeVisibleAsync();
            await page.GotoAsync("about:blank");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
    [Fact]
    [Trait("Category", "Browser")]
    public async Task TimelinePreferencesApplyAndSurviveRestartAndSimulationReset()
    {
        var directory = Directory.CreateTempSubdirectory("timeline-settings-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(directory.FullName, "sessions")).FullName;
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"), Path.Combine(logs, "rollout-cli.jsonl"));
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
            var settings = page.GetByRole(AriaRole.Region, new() { Name = "Timeline settings" });
            for (var run = 0; run < 2; run++)
            {
                await using var app = new SimulationBrowserTests.MonitorFactory(directory.FullName, logs);
                app.UseKestrel(0);
                using var client = app.CreateClient();
                await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
                await Button("Settings").ClickAsync();
                if (run == 0)
                {
                    await settings.GetByLabel("Row density").SelectOptionAsync("Compact");
                    await settings.GetByLabel("Default scale").SelectOptionAsync("LastMinute");
                    await settings.GetByLabel("Follow live by default").UncheckAsync();
                    await settings.GetByLabel("Show interactions").CheckAsync();
                    await settings.GetByLabel("Show completed agents").UncheckAsync();
                    await settings.GetByLabel("Tool and command execution").FillAsync("#123456");
                    await Button("Save timeline settings").ClickAsync();
                    await Expect(settings.GetByRole(AriaRole.Status)).ToHaveTextAsync("Timeline settings saved.");
                }
                else
                {
                    await Expect(settings.GetByLabel("Row density")).ToHaveValueAsync("Compact");
                    await Expect(settings.GetByLabel("Default scale")).ToHaveValueAsync("LastMinute");
                    await Expect(settings.GetByLabel("Follow live by default")).Not.ToBeCheckedAsync();
                    await Expect(settings.GetByLabel("Show interactions")).ToBeCheckedAsync();
                    await Expect(settings.GetByLabel("Show completed agents")).Not.ToBeCheckedAsync();
                    await Expect(settings.GetByLabel("Tool and command execution")).ToHaveValueAsync("#123456");
                }
                await Button("Settings").ClickAsync();
                var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" });
                await Expect(timeline).ToHaveCSSAsync("--row-height", "28px");
                var chart = timeline.Locator(".timeline-scroll");
                await Expect(chart).ToHaveAttributeAsync("data-from", new System.Text.RegularExpressions.Regex(@"^-?\d+$"));
                var duration = await chart.EvaluateAsync<long>("el => Number(el.dataset.to) - Number(el.dataset.from)");
                Assert.Equal(60_000, duration);
                await Button("Simulation").ClickAsync();
                await Button("Start").ClickAsync();
                await Expect(timeline).ToBeVisibleAsync();
                await Expect(timeline).ToHaveCSSAsync("--row-height", "28px");
                await Button("Reset").ClickAsync();
                await page.GotoAsync("about:blank");
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
    [Fact]
    [Trait("Category", "Browser")]
    public async Task InteractionLinesAndCompletedAgentFilterApplyToSimulation()
    {
        var directory = Directory.CreateTempSubdirectory("timeline-links-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(directory.FullName, "sessions")).FullName;
            await using var app = new SimulationBrowserTests.MonitorFactory(directory.FullName, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            await Button("Settings").ClickAsync();
            var settings = page.GetByRole(AriaRole.Region, new() { Name = "Timeline settings" });
            await settings.GetByLabel("Show interactions").CheckAsync();
            await Button("Save timeline settings").ClickAsync();
            await Button("Simulation").ClickAsync();
            await page.GetByLabel("Scenario").SelectOptionAsync("ExecutionOverview");
            await page.GetByLabel("Speed").SelectOptionAsync("X5");
            await Button("Start").ClickAsync();
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" });
            await Expect(timeline.Locator(".interaction-link").First).ToBeVisibleAsync();
            await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Simulation controls" }).GetByRole(AriaRole.Status)).ToHaveTextAsync("Completed");
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") })).ToHaveCountAsync(4);
            var builder = timeline.Locator(".execution-row").Filter(new() { Has = timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Builder", Exact = true }) });
            await builder.GetByRole(AriaRole.Button, new() { Name = "Toggle agent branch" }).ClickAsync();
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") })).ToHaveCountAsync(5);
            await Button("Settings").ClickAsync();
            await settings.GetByLabel("Show completed agents").UncheckAsync();
            await Button("Save timeline settings").ClickAsync();
            await Button("Settings").ClickAsync();
            await Expect(builder).ToBeVisibleAsync();
            await builder.GetByRole(AriaRole.Button, new() { Name = "Toggle agent branch" }).ClickAsync();
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("^Select agent") })).ToHaveCountAsync(4);
            await page.GotoAsync("about:blank");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

}

