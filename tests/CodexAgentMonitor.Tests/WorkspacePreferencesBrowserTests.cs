using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class WorkspacePreferencesBrowserTests
{
    [Fact]
    [Trait("Category", "Browser")]
    public async Task SettingsAndPanelLayoutApplyInBothModesAndSurviveRestart()
    {
        var directory = Directory.CreateTempSubdirectory("codex-workspace-browser-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(directory.FullName, "sessions")).FullName;
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cli", "rollout-cli.jsonl"),
                Path.Combine(logs, "rollout-cli.jsonl"));
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
            ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
            ILocator Handle(string name) => page.GetByRole(AriaRole.Separator, new() { Name = $"Resize {name}" });
            var navigation = page.GetByRole(AriaRole.Complementary, new() { Name = "Sessions" });
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            var session = navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("cli-example") });
            var general = page.GetByRole(AriaRole.Region, new() { Name = "General" });
            var theme = general.GetByLabel("Theme");
            var body = page.Locator("body");

            await using (var app = new SimulationBrowserTests.MonitorFactory(directory.FullName, logs))
            {
                app.UseKestrel(0);
                using var client = app.CreateClient();
                try
                {
                    await OpenAsync(page, client);
                    await Expect(session).ToBeVisibleAsync();
                    await Expect(body).ToHaveCSSAsync("color-scheme", "dark");
                    var darkPalette = await body.EvaluateAsync<string>("el => getComputedStyle(el).getPropertyValue('--mud-palette-surface')");

                    await Button("Settings").ClickAsync();
                    await theme.SelectOptionAsync("Light");
                    await general.GetByLabel("Default session view").SelectOptionAsync("Events");
                    await general.GetByLabel("Time format").SelectOptionAsync("TwelveHour");
                    await Button("Save general settings").ClickAsync();
                    await Expect(general.GetByRole(AriaRole.Status)).ToHaveTextAsync("General settings saved.");
                    await Expect(body).ToHaveCSSAsync("color-scheme", "light");
                    Assert.NotEqual(darkPalette,
                        await body.EvaluateAsync<string>("el => getComputedStyle(el).getPropertyValue('--mud-palette-surface')"));
                    var diagnostics = page.GetByRole(AriaRole.Region, new() { Name = "Diagnostics" });
                    await Expect(diagnostics).ToBeVisibleAsync();
                    await diagnostics.GetByLabel("Log level").SelectOptionAsync("Warning");
                    await diagnostics.GetByLabel("Parser diagnostics").CheckAsync();
                    await Button("Save diagnostics").ClickAsync();
                    await Expect(diagnostics.GetByRole(AriaRole.Status)).ToHaveTextAsync("Diagnostics settings saved.");
                    await Expect(diagnostics.GetByText("Indexed sources:", new() { Exact = false })).ToBeVisibleAsync();
                    await session.ClickAsync();
                    await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Session events" })).ToBeVisibleAsync();
                    await Expect(inspector.Locator("dt", new() { HasText = "Started" }).Locator("+ dd"))
                        .ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"\d\s[AP]M$"));

                    await Handle("Navigation").PressAsync("ArrowRight");
                    await Expect(Handle("Navigation")).ToHaveAttributeAsync("aria-valuenow", "288");
                    var handle = (await Handle("Inspector").BoundingBoxAsync())!;
                    await page.Mouse.MoveAsync(handle.X + handle.Width / 2, handle.Y + handle.Height / 2);
                    await page.Mouse.DownAsync();
                    await page.Mouse.MoveAsync(handle.X + handle.Width / 2 - 60, handle.Y + handle.Height / 2, new() { Steps = 4 });
                    await page.Mouse.UpAsync();
                    await Expect(Handle("Inspector")).ToHaveAttributeAsync("aria-valuenow", "348");
                    await Button("Collapse Navigation").ClickAsync();
                    await Button("Collapse Inspector").ClickAsync();
                    await Expect(navigation).ToBeHiddenAsync();
                    await Expect(inspector).ToBeHiddenAsync();

                    await Button("Simulation").ClickAsync();
                    await Button("Settings").ClickAsync();
                    await Expect(theme).ToHaveValueAsync("Light");
                    await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Diagnostics" })).ToHaveCountAsync(0);
                    await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
                    await theme.SelectOptionAsync("System");
                    await Button("Save general settings").ClickAsync();
                    await Expect(body).ToHaveCSSAsync("color-scheme", "light dark");
                    await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
                    await Expect(body).ToHaveCSSAsync("background-color", "rgb(17, 21, 28)");
                    await Expect(body).ToHaveCSSAsync("--mud-palette-surface", darkPalette.Trim());
                    await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
                    await Expect(body).ToHaveCSSAsync("background-color", "rgb(248, 249, 252)");
                    await Button("Settings").ClickAsync();
                    await Button("Start").ClickAsync();
                    await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Session events" })).ToBeVisibleAsync();
                    await Button("Expand Navigation").ClickAsync();
                    await Expect(session).ToHaveCountAsync(0);
                    await Button("Collapse Navigation").ClickAsync();
                    await Expect(Button("Expand Navigation")).ToBeVisibleAsync();
                }
                finally
                {
                    await page.GotoAsync("about:blank");
                }
            }

            await using (var app = new SimulationBrowserTests.MonitorFactory(directory.FullName, logs))
            {
                app.UseKestrel(0);
                using var client = app.CreateClient();
                try
                {
                    await OpenAsync(page, client);
                    await Expect(navigation).ToBeHiddenAsync();
                    await Expect(inspector).ToBeHiddenAsync();
                    await Expect(body).ToHaveCSSAsync("color-scheme", "light dark");
                    await Button("Expand Navigation").ClickAsync();
                    await Button("Expand Inspector").ClickAsync();
                    await Expect(Handle("Navigation")).ToHaveAttributeAsync("aria-valuenow", "288");
                    await Expect(Handle("Inspector")).ToHaveAttributeAsync("aria-valuenow", "348");
                    await Expect(page.Locator(".workspace-panel-navigation")).ToHaveCSSAsync("width", "288px");
                    await Expect(page.Locator(".workspace-panel-inspector")).ToHaveCSSAsync("width", "348px");
                    await Expect(session).ToBeVisibleAsync();
                    await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Session events" })).ToBeVisibleAsync();
                    await Button("Settings").ClickAsync();
                    await Expect(general.GetByLabel("Time format")).ToHaveValueAsync("TwelveHour");
                    var diagnostics = page.GetByRole(AriaRole.Region, new() { Name = "Diagnostics" });
                    await Expect(diagnostics.GetByLabel("Log level")).ToHaveValueAsync("Warning");
                    await Expect(diagnostics.GetByLabel("Parser diagnostics")).ToBeCheckedAsync();
                }
                finally
                {
                    await page.GotoAsync("about:blank");
                }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static Task OpenAsync(IPage page, HttpClient client) => page.RunAndWaitForWebSocketAsync(() =>
        page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
}
