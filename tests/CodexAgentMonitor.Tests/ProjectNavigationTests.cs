using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class ProjectNavigationTests : IAsyncLifetime
{
    private readonly string workspace = Directory.CreateTempSubdirectory("codex-navigation-").FullName;

    [Fact]
    public async Task ProjectEditsSurviveRestartAndNewTelemetryWithoutChangingWorktreesOrSimulation()
    {
        var index = await OpenIndexAsync();
        await AddSessionAsync(index, "alpha", "Alpha", "alpha", 1, EventKind.TurnCompleted);
        await AddSessionAsync(index, "beta", "Beta", "beta", 2, EventKind.TurnStarted);
        await AddSessionAsync(index, "gamma", "Gamma", "gamma", 3, EventKind.AgentDiscovered);
        await AddSessionAsync(index, "alpha", "Simulation Alpha", "alpha", 1, EventKind.TurnStarted, DataOrigin.Simulation);
        var projects = (await index.ListSessionsAsync(DataOrigin.Codex)).ToDictionary(session => session.Id, session => session.ProjectId!);

        Assert.False(await index.MergeProjectsAsync(DataOrigin.Codex, projects["alpha"], projects["alpha"]));
        Assert.False(await index.MergeProjectsAsync(DataOrigin.Codex, projects["alpha"], "absent"));
        Assert.True(await index.MergeProjectsAsync(DataOrigin.Codex, projects["alpha"], projects["beta"]));
        Assert.True(await index.MergeProjectsAsync(DataOrigin.Codex, projects["beta"], projects["gamma"]));
        Assert.True(await index.RenameProjectAsync(DataOrigin.Codex, projects["gamma"], "  Combined  "));
        Assert.True(await index.SetProjectHiddenAsync(DataOrigin.Codex, projects["gamma"], true));
        Assert.False(await index.RenameProjectAsync(DataOrigin.Codex, projects["alpha"], "Moved"));

        index = await OpenIndexAsync();
        await AddSessionAsync(index, "alpha-new", "New chat", "alpha", 4, EventKind.TurnStarted);
        var updated = await index.ListSessionsAsync(DataOrigin.Codex);
        Assert.Equal(4, updated.Count);
        Assert.All(updated, session =>
        {
            Assert.Equal(projects["gamma"], session.ProjectId);
            Assert.Equal("Combined", session.ProjectDisplayName);
            Assert.True(session.ProjectHidden);
        });
        Assert.Equal(Path.Combine(workspace, "alpha"), updated.Single(session => session.Id == "alpha-new").Worktree);
        Assert.Equal(Path.Combine(workspace, "beta"), updated.Single(session => session.Id == "beta").Worktree);
        Assert.True(updated.Single(session => session.Id == "alpha").IsFinished);
        Assert.Null(updated.Single(session => session.Id == "gamma").HasErrors);
        Assert.Equal(4, (await index.ReadProjectStatisticsAsync(DataOrigin.Codex, projects["gamma"])).Calculate().Agents);

        var simulated = Assert.Single(await index.ListSessionsAsync(DataOrigin.Simulation));
        Assert.Equal(projects["alpha"], simulated.ProjectId);
        Assert.Equal("alpha", simulated.ProjectDisplayName);
        Assert.False(simulated.ProjectHidden);
        await index.ClearSimulationAsync();
        Assert.Equal(updated, await index.ListSessionsAsync(DataOrigin.Codex));
        Assert.True(await index.SetProjectHiddenAsync(DataOrigin.Codex, projects["gamma"], false));
        index = await OpenIndexAsync();
        Assert.All(await index.ListSessionsAsync(DataOrigin.Codex), session => Assert.False(session.ProjectHidden));
    }

    [Fact]
    [Trait("Category", "Browser")]
    public async Task NavigationSearchSortCollapseFilterAndProjectActionsWorkAfterReload()
    {
        var logs = Directory.CreateDirectory(Path.Combine(workspace, "sessions")).FullName;
        await using var app = new SimulationBrowserTests.MonitorFactory(workspace, logs);
        app.UseKestrel(0);
        using var client = app.CreateClient();
        var index = app.Services.GetRequiredService<LocalTelemetryIndex>();
        await AddSessionAsync(index, "active", "Working chat", "Alpha", 2, EventKind.TurnStarted);
        await AddSessionAsync(index, "complete", "Finished chat", "Alpha", 5, EventKind.TurnCompleted);
        await AddSessionAsync(index, "unknown", "Unobserved chat", "Beta", 6, EventKind.AgentDiscovered);
        var child = new AgentIdentity("child", null, "active", "Worker", null, null, null, null, null);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        Task OpenAsync() => page.RunAndWaitForWebSocketAsync(() =>
            page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
        await OpenAsync();

        var navigation = page.GetByRole(AriaRole.Complementary, new() { Name = "Sessions" });
        var alpha = navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("^Alpha .*active") });
        var beta = navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("^Beta .*active") });
        var running = navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("^Working chat") });
        var complete = navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("^Finished chat") });
        await Expect(alpha).ToContainTextAsync("1 active");
        await Expect(beta).ToContainTextAsync("N/A active");
        await Expect(navigation.Locator(".project").First).ToContainTextAsync("Beta");
        await index.CommitAsync(new(DataOrigin.Codex, "child", child,
            [new SourceEvent(new("failure", "test", EventKind.ToolResult, 4)
                { OperationId = "tool", ActivityKind = ActivityKind.ToolExecution, Status = "failed" })]));
        await Expect(running).ToContainTextAsync("Errors");
        var alphaHeader = page.GetByRole(AriaRole.Button, new() { NameRegex = new("^Alpha .*active") });
        await Expect(navigation.Locator(".navigation-project").Filter(new() { Has = alphaHeader }).Locator(".session-link").First)
            .ToContainTextAsync("Working chat");
        await alpha.ClickAsync();
        await Expect(running).ToHaveCountAsync(0);
        await alpha.ClickAsync();
        await Expect(running).ToBeVisibleAsync();

        await navigation.GetByLabel("Sort").SelectOptionAsync("Name");
        await Expect(navigation.Locator(".project").First).ToContainTextAsync("Alpha");
        var search = page.GetByRole(AriaRole.Searchbox, new() { Name = "Search projects and sessions" });
        await search.FillAsync("finished");
        await Expect(complete).ToBeVisibleAsync();
        await Expect(running).ToHaveCountAsync(0);
        await navigation.GetByLabel("Show completed").UncheckAsync();
        await Expect(complete).ToHaveCountAsync(0);
        await search.ClearAsync();
        await Expect(running).ToBeVisibleAsync();
        await navigation.GetByLabel("Show completed").CheckAsync();

        ILocator Button(string name) => navigation.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        await Button("Manage Alpha").ClickAsync();
        await navigation.GetByLabel("Project name").FillAsync("Combined");
        await Button("Rename").ClickAsync();
        await Button("Manage Beta").ClickAsync();
        await navigation.GetByLabel("Merge into").SelectOptionAsync(new SelectOptionValue { Label = "Combined" });
        await Button("Merge").ClickAsync();
        await Expect(beta).ToHaveCountAsync(0);
        await Expect(navigation.Locator(".navigation-project")).ToHaveCountAsync(1);
        await Button("Manage Combined").ClickAsync();
        await Button("Hide project").ClickAsync();
        await Expect(navigation.Locator(".navigation-project")).ToHaveCountAsync(0);

        await OpenAsync();
        await Expect(navigation.Locator(".navigation-project")).ToHaveCountAsync(0);
        await navigation.GetByLabel("Show hidden projects").CheckAsync();
        await Button("Manage Combined").ClickAsync();
        await Button("Restore project").ClickAsync();
        await Expect(running).ToBeVisibleAsync();
        await Expect(navigation.GetByRole(AriaRole.Button, new() { NameRegex = new("^Unobserved chat") }))
            .ToContainTextAsync("Errors N/A");
    }

    private async Task<LocalTelemetryIndex> OpenIndexAsync()
    {
        var index = new LocalTelemetryIndex(Path.Combine(workspace, "codex.sqlite"), Path.Combine(workspace, "simulation.sqlite"));
        await index.InitializeAsync();
        return index;
    }

    private Task AddSessionAsync(LocalTelemetryIndex index, string id, string name, string project, long? time,
        EventKind kind, DataOrigin origin = DataOrigin.Codex)
    {
        var agent = new AgentIdentity(id, id, null, name, null, null, Path.Combine(workspace, project), null, null);
        return index.CommitAsync(new(origin, id, agent,
            [new SourceEvent(new(id, "test", kind, time) { TurnId = "turn" })]));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        for (var attempt = 0; ; attempt++)
        {
            foreach (var fileName in new[] { "codex.sqlite", "simulation.sqlite" })
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(workspace, fileName),
                    DefaultTimeout = 5
                }.ToString());
                SqliteConnection.ClearPool(connection);
            }

            try
            {
                Directory.Delete(workspace, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(50);
            }
        }
    }
}
