using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using CodexAgentMonitor.Simulation;
using CodexAgentMonitor.Web;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CodexAgentMonitor.Tests;

public sealed class AgentAssignmentTests
{
    [Fact]
    public void LatestAssignmentRequiresAnUnambiguousObservedRecipientAndOrder()
    {
        AgentSummary Agent(string id, string path) => new(id, "root", "root", null, null, path, null, null, null, null, null, null, null, AgentStatus.Unknown);
        SessionCommunication Assignment(string id, long? at, string recipient, CommunicationKind kind = CommunicationKind.TaskAssignment) =>
            new(id, "root", id, null, at, null, null, new(kind, "root", [recipient]), id);
        var agents = new[] { Agent("worker", "/root/worker"), Agent("other", "/root/other") };
        var spawn = Assignment("spawn", 1, "worker", CommunicationKind.Spawn);
        var followup = Assignment("followup", 2, "/root/worker");
        Assert.Same(spawn, AgentAssignment.FindLatest([spawn], agents, "worker"));
        Assert.Same(followup, AgentAssignment.FindLatest([spawn, followup], agents, "worker"));
        Assert.Null(AgentAssignment.FindLatest([Assignment("unknown", 3, "worker-alias")], agents, "worker"));
        Assert.Null(AgentAssignment.FindLatest([spawn, Assignment("untimed", null, "worker")], agents, "worker"));
        Assert.Null(AgentAssignment.FindLatest([spawn, Assignment("tie", 1, "worker")], agents, "worker"));
        Assert.Null(AgentAssignment.FindLatest([spawn], [Agent("worker", "worker"), Agent("other", "worker")], "worker"));
        Assert.Null(AgentAssignment.FindLatest([Assignment("message", 1, "worker", CommunicationKind.Message)], agents, "worker"));
    }

    [Fact]
    public async Task SimulationAssignmentsRemainIsolatedFromRealHistory()
    {
        var directory = Directory.CreateTempSubdirectory("assignment-simulation-");
        try
        {
            var index = new LocalTelemetryIndex(Path.Combine(directory.FullName, "history.db"), Path.Combine(directory.FullName, "simulation.db"));
            await index.InitializeAsync();
            var scenario = new SimulationScenario(SimulationScenarioKind.ParallelAgents);
            await foreach (var batch in scenario.ReadAsync(CancellationToken.None))
                await index.CommitAsync(batch);
            var agents = await index.ListAgentsAsync(DataOrigin.Simulation, scenario.PrimarySessionId);
            var interactions = await index.ListCommunicationAsync(DataOrigin.Simulation, scenario.PrimarySessionId);
            var assignment = Assert.Single(interactions, item => item.Details.Kind == CommunicationKind.TaskAssignment);
            var recipient = Assert.Single(agents, agent => agent.Id == assignment.Details.Recipients[0]);
            Assert.Same(assignment, AgentAssignment.FindLatest(interactions, agents, recipient.Id));
            Assert.Equal(assignment.Details.Message, await AgentAssignment.ReadAsync(index, DataOrigin.Simulation, scenario.PrimarySessionId, assignment));
            Assert.Empty(await index.ListCommunicationAsync(DataOrigin.Codex, scenario.PrimarySessionId));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
    [Fact]
    [Trait("Category", "Browser")]
    public async Task InspectorShowsRedactedAssignmentAndUpdatesOnReassignment()
    {
        var directory = Directory.CreateTempSubdirectory("agent-assignment-");
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(directory.FullName, "sessions")).FullName;
            var root = Path.Combine(logs, "rollout-root.jsonl");
            await File.WriteAllLinesAsync(root,
            [
                """{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"root","cwd":"/example","agent_path":"/root"}}""",
                """{"timestamp":"2026-12-01T10:00:01Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"spawn_agent","call_id":"spawn","arguments":"{\"message\":\"First task password=secretExample\"}"}}""",
                """{"timestamp":"2026-12-01T10:00:02Z","type":"response_item","payload":{"type":"function_call_output","call_id":"spawn","output":"{\"task_name\":\"/root/worker\"}"}}"""
            ]);
            await File.WriteAllLinesAsync(Path.Combine(logs, "rollout-worker.jsonl"),
            ["""{"timestamp":"2026-12-01T10:00:00Z","type":"session_meta","payload":{"id":"worker","source":{"subagent":{"thread_spawn":{"parent_thread_id":"root","agent_path":"/root/worker"}}}}}"""]);
            await using var app = new SimulationBrowserTests.MonitorFactory(directory.FullName, logs);
            app.UseKestrel(0);
            using var client = app.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.RunAndWaitForWebSocketAsync(() => page.GotoAsync(client.BaseAddress!.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }));
            var timeline = page.GetByRole(AriaRole.Region, new() { Name = "Execution timeline" });
            var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
            await timeline.GetByRole(AriaRole.Button, new() { Name = "Select agent /root/worker" }).ClickAsync();
            var task = inspector.Locator("dt").Filter(new() { HasText = "Task" }).Locator("+ dd");
            await Expect(task).ToHaveTextAsync("First task password=[redacted]");
            await File.AppendAllTextAsync(root, """
                {"timestamp":"2026-12-01T10:00:03Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"followup_task","call_id":"next","arguments":"{\"target\":\"/root/worker\",\"message\":\"Second task <script>bad</script>\"}"}}
                """ + "\n");
            await Expect(task).ToHaveTextAsync("Second task <script>bad</script>");
            await Expect(task.Locator("script")).ToHaveCountAsync(0);
            await File.AppendAllTextAsync(root, """
                {"timestamp":"2026-12-01T10:00:04Z","type":"response_item","payload":{"type":"function_call","namespace":"collaboration","name":"followup_task","call_id":"missing","arguments":"{\"target\":\"/root/worker\"}"}}
                """ + "\n");
            await Expect(task).ToHaveTextAsync("N/A");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}

