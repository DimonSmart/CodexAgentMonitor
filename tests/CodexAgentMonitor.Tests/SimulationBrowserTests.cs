using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class SimulationBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task PlaybackControlsUpdateTimelineAndKeepCodexHistory()
    {
        var workspace = Directory.CreateTempSubdirectory("codex-simulation-browser-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"),
                Path.Combine(logs, "rollout-cli.jsonl"));
            await using var app = new MonitorFactory(workspace, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() =>
                page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));

            var navigation = page.GetByRole(AriaRole.Complementary, new() { Name = "Sessions" });
            await Expect(navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("cli-example") })).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Simulation", Exact = true }).ClickAsync();
            var controls = page.GetByRole(AriaRole.Region, new() { Name = "Simulation controls" });
            var selector = controls.GetByLabel("Scenario");
            var speed = controls.GetByLabel("Speed");
            var status = controls.GetByRole(AriaRole.Status);
            ILocator Control(string label) => controls.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
            await Expect(selector.Locator("option")).ToHaveCountAsync(11);
            await Expect(speed).ToHaveValueAsync("X1");
            await Expect(selector).ToHaveValueAsync("ParallelAgents");
            await Expect(navigation.GetByText("No simulations yet.")).ToBeVisibleAsync();
            await Expect(navigation.GetByText("cli-example")).ToHaveCountAsync(0);

            await selector.SelectOptionAsync("ToolRetry");
            await Control("Start").ClickAsync();
            await Expect(status).ToHaveTextAsync("Running");
            var overview = page.GetByRole(AriaRole.Region, new() { Name = "Agent Execution" });
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            ILocator AgentRow(string name) => overview.GetByRole(AriaRole.Button, new() { Name = $"Select agent {name}", Exact = true });
            await Expect(AgentRow("Build agent")).ToBeVisibleAsync();
            await Control("Pause").ClickAsync();
            await Expect(status).ToHaveTextAsync("Paused");
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Expand Inspector" })).ToBeVisibleAsync();
            await AgentRow("Build agent").ClickAsync();
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Agent" })).ToBeVisibleAsync();
            await Expect(inspector.GetByText("Model", new() { Exact = true }).Locator("+ dd")).ToHaveTextAsync("N/A");
            await Expect(inspector.Locator("dt", new() { HasText = "Children" }).Locator("+ dd")).ToHaveTextAsync("0");
            var turn = overview.Locator(".execution-span").First;
            await turn.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Execution" })).ToBeVisibleAsync();
            await Expect(inspector.Locator("dt", new() { HasText = "Ended" }).Locator("+ dd")).ToHaveTextAsync("N/A");
            await Expect(Control("Start")).ToBeDisabledAsync();
            await inspector.GetByRole(AriaRole.Button, new() { Name = "Inspect Execution" }).ClickAsync();
            foreach (var value in new[] { "X5", "X10", "X50" })
            {
                await speed.SelectOptionAsync(value);
                await Expect(speed).ToHaveValueAsync(value);
            }
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("Build \\(retry\\)") }))
                .ToHaveCountAsync(0);

            await timeline.GetByRole(AriaRole.Button, new() { Name = "Zoom in" }).ClickAsync();
            var liveChart = timeline.Locator(".timeline-scroll");
            await Expect(timeline.GetByRole(AriaRole.Button, new() { Name = "Follow live" })).ToBeVisibleAsync();
            var pausedFrom = await liveChart.GetAttributeAsync("data-from");
            var pausedTo = await liveChart.GetAttributeAsync("data-to");
            await Control("Resume").ClickAsync();
            await Expect(status).ToHaveTextAsync("Completed");
            Assert.Equal(pausedFrom, await liveChart.GetAttributeAsync("data-from"));
            Assert.Equal(pausedTo, await liveChart.GetAttributeAsync("data-to"));
            await timeline.GetByRole(AriaRole.Button, new() { Name = "Fit to session" }).ClickAsync();
            await Expect(inspector.Locator("dt", new() { HasText = "Outcome" }).Locator("+ dd")).ToHaveTextAsync("Completed");
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("Build \\(first attempt\\).*failed") }))
                .ToBeVisibleAsync();
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new("Build \\(retry\\).*completed") }))
                .ToBeVisibleAsync();
            await timeline.GetByRole(AriaRole.Button, new() { NameRegex = new(@"Build \(retry\).*completed") }).ClickAsync();
            await Expect(inspector.Locator("dt", new() { HasText = "Exit code" }).Locator("+ dd")).ToHaveTextAsync("0");
            var chart = timeline.Locator(".timeline-scroll");
            await timeline.GetByRole(AriaRole.Button, new() { Name = "Fit to session" }).ClickAsync();
            var fullFrom = await chart.GetAttributeAsync("data-from");
            var fullTo = await chart.GetAttributeAsync("data-to");
            await timeline.GetByRole(AriaRole.Button, new() { Name = "Fit to selection" }).ClickAsync();
            await Expect(chart).Not.ToHaveAttributeAsync("data-from", fullFrom!);
            var fittedFrom = await chart.GetAttributeAsync("data-from");
            var fittedTo = await chart.GetAttributeAsync("data-to");
            Assert.True(long.Parse(fittedTo!) - long.Parse(fittedFrom!) < long.Parse(fullTo!) - long.Parse(fullFrom!), $"full {fullFrom}-{fullTo}; fitted {fittedFrom}-{fittedTo}");
            await timeline.GetByRole(AriaRole.Button, new() { Name = "Fit to session" }).ClickAsync();
            await Expect(chart).ToHaveAttributeAsync("data-from", fullFrom!);
            await timeline.GetByLabel("Filter operations").SelectOptionAsync("errors");
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new(@"Build \(retry\)") })).ToHaveCountAsync(0);
            await Expect(timeline.GetByRole(AriaRole.Button, new() { NameRegex = new(@"Build \(first attempt\).*failed") })).ToBeVisibleAsync();
            Assert.Equal(fullFrom, await chart.GetAttributeAsync("data-from"));
            Assert.Equal(fullTo, await chart.GetAttributeAsync("data-to"));
            await timeline.GetByLabel("Filter operations").SelectOptionAsync("commands");
            var retry = timeline.GetByRole(AriaRole.Button, new() { NameRegex = new(@"Build \(retry\).*completed") });
            await Expect(retry).ToBeVisibleAsync();
            await retry.DblClickAsync();
            await Expect(chart).ToHaveAttributeAsync("data-from", fittedFrom!);
            Assert.Equal(fittedTo, await chart.GetAttributeAsync("data-to"));
            await timeline.GetByLabel("Time format").SelectOptionAsync("relative");
            await Expect(timeline.Locator(".ticks time").First).ToContainTextAsync("+");
            await timeline.GetByLabel("Filter agents").SelectOptionAsync("sub");
            await Expect(timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Build agent" })).ToHaveCountAsync(0);
            await timeline.GetByLabel("Filter agents").SelectOptionAsync("all");
            await Expect(timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent Build agent" })).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Back to Agent Execution" }).ClickAsync();
            await Expect(AgentRow("Build agent")).ToBeVisibleAsync();
            await navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("Build agent") }).ClickAsync();
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Session" })).ToBeVisibleAsync();

            await selector.SelectOptionAsync("MultipleProjects");
            await Control("Start").ClickAsync();
            await Expect(status).ToHaveTextAsync("Completed");
            foreach (var project in new[] { "Catalog", "Billing", "Search" })
            {
                var session = navigation.GetByRole(AriaRole.Button, new() { NameRegex = new($"{project} coordinator") });
                await Expect(session).ToBeVisibleAsync();
                await session.ClickAsync();
                await Expect(AgentRow($"{project} coordinator")).ToBeVisibleAsync();
            }

            await speed.SelectOptionAsync("X1");
            await selector.SelectOptionAsync("LongWait");
            await Control("Start").ClickAsync();
            await Expect(AgentRow("Waiting coordinator").Locator(".agent-details")).ToHaveTextAsync("Waiting");
            await Control("Pause").ClickAsync();
            await Expect(status).ToHaveTextAsync("Paused");
            await Control("Reset").ClickAsync();
            await Expect(status).ToHaveTextAsync("Ready");
            await Expect(navigation.GetByText("No simulations yet.")).ToBeVisibleAsync();
            await Expect(overview).ToHaveCountAsync(0);
            await page.GetByRole(AriaRole.Button, new() { Name = "Codex", Exact = true }).ClickAsync();
            await Expect(navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("cli-example") })).ToBeVisibleAsync();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    internal sealed class MonitorFactory(string data, string logs) : WebApplicationFactory<SimulationPlayback>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Monitor:Port"] = "0",
                ["Monitor:DataDirectory"] = data,
                ["Monitor:ReconciliationSeconds"] = "1"
            }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<CodexLogSource>();
                services.AddSingleton(provider => new CodexLogSource(provider.GetRequiredService<CodexLogReader>(),
                    Path.GetDirectoryName(logs)!, TimeSpan.FromSeconds(1), provider.GetRequiredService<ILogger<CodexLogSource>>()));
            });
        }
    }
}



