using System.Runtime.CompilerServices;
using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Simulation;

public enum SimulationScenarioKind
{
    SingleAgent, ParallelAgents, NestedAgents, SequentialAgents, Reactivation,
    LongWait, ToolRetry, MultipleProjects, LargeSession, IncompleteTelemetry, ExecutionOverview
}

public sealed class SimulationScenario(SimulationScenarioKind kind, SimulationClock? clock = null) : ITelemetrySource
{
    public long Epoch { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string PrimarySessionId { get; } = $"simulation-{Guid.NewGuid():N}";

    public async IAsyncEnumerable<TelemetryBatch> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var scenario = new Sequence(PrimarySessionId, Epoch);
        scenario.Build(kind);
        foreach (var (delay, batch) in scenario.Batches())
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var delivery = clock is null ? null : await clock.WaitToDeliverAsync(delay, cancellationToken);
            yield return batch;
        }
    }

    private sealed class Sequence(string primarySessionId, long epoch)
    {
        private readonly List<(int Due, AgentIdentity Agent, SourceEvent Entry)> entries = [];

        public IEnumerable<(TimeSpan Delay, TelemetryBatch Batch)> Batches() =>
            entries.OrderBy(item => item.Due).GroupBy(item => (item.Due, item.Agent))
                .Select(group => (TimeSpan.FromMilliseconds(group.Key.Due),
                    new TelemetryBatch(DataOrigin.Simulation, group.Key.Agent.Id, group.Key.Agent,
                        group.Select(item => item.Entry).ToArray())));

        public void Build(SimulationScenarioKind scenario)
        {
            switch (scenario)
            {
                case SimulationScenarioKind.SingleAgent:
                    var solo = Start(Root("Solo agent"), 0);
                    Operation(solo, "read", "Read project files", ActivityKind.FileReading, 1_000, 2_500,
                        files: [new("src/Example.cs", FileOperationKind.Read)]);
                    Operation(solo, "edit", "Edit implementation", ActivityKind.FileEditing, 3_000, 5_000,
                        files: [new("src/Example.cs", FileOperationKind.Write), new("tests/ExampleTests.cs", FileOperationKind.Create),
                            new("src/OldExample.cs", FileOperationKind.Delete)]);
                    Operation(solo, "response", "Summarize changes", ActivityKind.Response, 5_500, 7_000);
                    Turn(solo, 7_000, complete: true);
                    break;
                case SimulationScenarioKind.ParallelAgents:
                    Parallel(Root("Coordinator"));
                    break;
                case SimulationScenarioKind.NestedAgents:
                    var lead = Start(Root("Team lead"), 0);
                    var architect = Start(Child(lead, "architect", "Architect"), 1_000);
                    var implementer = Start(Child(architect, "implementer", "Implementer"), 2_000);
                    var verifier = Start(Child(implementer, "verifier", "Verifier"), 3_000);
                    Operation(verifier, "test", "Run integration tests", ActivityKind.Tests, 4_000, 7_000);
                    Turn(verifier, 7_500, complete: true);
                    Turn(implementer, 8_000, complete: true);
                    Turn(architect, 8_500, complete: true);
                    Turn(lead, 9_000, complete: true);
                    break;
                case SimulationScenarioKind.SequentialAgents:
                    var manager = Start(Root("Task manager"), 0);
                    string[] team = ["Researcher", "Developer", "Reviewer"];
                    for (var index = 0; index < team.Length; index++)
                    {
                        var name = team[index];
                        var start = 1_000 + 3_000 * index;
                        var agent = Start(Child(manager, name.ToLowerInvariant(), name), start);
                        Operation(agent, "work", "Complete assigned task", ActivityKind.ToolExecution, start + 500, start + 2_000);
                        Turn(agent, start + 2_500, complete: true);
                    }
                    Turn(manager, 10_000, complete: true);
                    break;
                case SimulationScenarioKind.Reactivation:
                    var coordinator = Start(Root("Reactivation coordinator"), 0);
                    var reviewer = Start(Child(coordinator, "reviewer", "Reviewer"), 1_000);
                    Operation(reviewer, "first-review", "Review implementation", ActivityKind.FileReading, 2_000, 3_500);
                    Turn(reviewer, 4_000, complete: true);
                    Turn(reviewer, 6_000, turn: "turn-2");
                    Operation(reviewer, "second-review", "Review requested changes", ActivityKind.FileReading, 6_500, 8_500,
                        turn: "turn-2");
                    Turn(reviewer, 9_000, complete: true, turn: "turn-2");
                    Turn(coordinator, 10_000, complete: true);
                    break;
                case SimulationScenarioKind.LongWait:
                    var orchestrator = Start(Root("Waiting coordinator"), 0);
                    var worker = Start(Child(orchestrator, "worker", "Background worker"), 1_000);
                    Operation(orchestrator, "wait", "Wait for background worker", ActivityKind.WaitingForAgents, 2_000, 32_000,
                        communication: new(CommunicationKind.Wait, orchestrator.Id, [worker.Id], Result: "Worker completed"));
                    AgentState(orchestrator, "waiting", 2_000);
                    Operation(worker, "verify", "Run verification suite", ActivityKind.Tests, 3_000, 30_000);
                    Turn(worker, 31_000, complete: true);
                    AgentState(orchestrator, "running", 32_000);
                    Turn(orchestrator, 33_000, complete: true);
                    break;
                case SimulationScenarioKind.ToolRetry:
                    var builder = Start(Root("Build agent"), 0);
                    Operation(builder, "build-1", "Build (first attempt)", ActivityKind.CommandExecution, 1_000, 3_000,
                        exitCode: 1);
                    Operation(builder, "fix", "Fix missing dependency", ActivityKind.FileEditing, 4_000, 6_000);
                    Operation(builder, "build-2", "Build (retry)", ActivityKind.CommandExecution, 7_000, 10_000, exitCode: 0);
                    Turn(builder, 10_500, complete: true);
                    break;
                case SimulationScenarioKind.MultipleProjects:
                    Parallel(Root("Catalog coordinator", project: "Catalog"));
                    Parallel(Root("Billing coordinator", project: "Billing", sessionSuffix: "-billing"), offset: 1_000);
                    Parallel(Root("Search coordinator", project: "Search", sessionSuffix: "-search"), offset: 2_000);
                    break;
                case SimulationScenarioKind.LargeSession:
                    LargeSession();
                    break;
                case SimulationScenarioKind.IncompleteTelemetry:
                    IncompleteTelemetry();
                    break;
                case SimulationScenarioKind.ExecutionOverview:
                    ExecutionOverview();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario));
            }
        }

        private void Parallel(AgentIdentity lead, int offset = 0)
        {
            Start(lead, offset);
            var analyst = Start(Child(lead, "analysis", "Analyst"), offset + 1_000);
            var builder = Start(Child(lead, "build", "Builder"), offset + 2_000);
            Add(lead, Event(EventKind.Marker, offset + 2_100) with
            {
                TurnId = "turn-1", ActivityKind = ActivityKind.AgentCommunication, Label = "Assigned parallel tasks",
                Communication = new(CommunicationKind.TaskAssignment, lead.Id, [analyst.Id, builder.Id],
                    "Inspect the project files and verify the build.")
            }, offset + 2_100);
            Operation(analyst, "search", "Search files", ActivityKind.FileReading, offset + 3_000, offset + 6_000,
                files: [new($"/{lead.WorkingDirectory}/src/Example.cs", FileOperationKind.Read)]);
            Operation(builder, "build", "Build", ActivityKind.CommandExecution, offset + 4_000, offset + 8_000,
                files: [new($"/{lead.WorkingDirectory}/src/Example.cs", FileOperationKind.Write)]);
            Operation(builder, "lint", "Check formatting", ActivityKind.Tests, offset + 5_000, offset + 7_000);
            Operation(lead, "wait", "Wait for agents", ActivityKind.WaitingForAgents, offset + 4_500, offset + 9_000,
                communication: new(CommunicationKind.Wait, lead.Id, [analyst.Id, builder.Id], Result: "Both agents completed"));
            AgentState(lead, "waiting", offset + 4_500);
            AgentState(lead, "running", offset + 9_000);
            Operation(lead, "response", "Summarize results", ActivityKind.Response, offset + 9_000, offset + 10_000);
            Tokens(analyst, offset + 6_500, new(400, 200, 150, 100, 550));
            Tokens(builder, offset + 8_100, new(500, 300, 180, 90, 680));
            Tokens(lead, offset + 9_900, new(300, 100, 110, 75, 410));
            Turn(analyst, offset + 7_000, complete: true);
            Turn(builder, offset + 8_500, complete: true);
            Add(builder, Event(EventKind.Marker, offset + 8_600) with
            {
                TurnId = "turn-1", ActivityKind = ActivityKind.AgentCommunication, Label = "Reported build result",
                Communication = new(CommunicationKind.Result, builder.Id, [lead.Id], Result: "Build and formatting checks passed.")
            }, offset + 8_600);
            Turn(lead, offset + 10_000, complete: true);
        }

        private void LargeSession()
        {
            var lead = Start(Root("Load test coordinator"), 0);
            for (var index = 0; index < 200; index++)
            {
                var name = $"Worker {index + 1}";
                var start = 1_000 + 1_000 * (index / 10);
                var worker = Start(Child(lead, $"worker-{index + 1}", name), start);
                for (var task = 0; task < 8; task++)
                {
                    var time = start + 250 + 400 * task;
                    Operation(worker, $"task-{task + 1}", $"Check module {task + 1}",
                        ActivityKind.Tests, time, time + 700);
                }
                Turn(worker, start + 4_000, complete: true);
            }
            Turn(lead, 25_000, complete: true);
        }

        private void ExecutionOverview()
        {
            var root = Start(Root("Execution coordinator"), 0);
            var reviewer = Child(root, "review", "Reviewer");
            var builder = Child(root, "build", "Builder");
            Assign(root, reviewer, "Review the implementation", 500);
            Assign(root, builder, "Build and test", 600);
            Start(reviewer, 1_000);
            Start(builder, 1_500);
            var verifier = Child(builder, "verify", "Verifier");
            Assign(builder, verifier, "Run integration tests", 2_000);
            Start(verifier, 2_500);
            Operation(builder, "first-build", "Build first attempt", ActivityKind.CommandExecution, 2_000, 3_000, exitCode: 1);
            Operation(builder, "retry-build", "Build retry", ActivityKind.CommandExecution, 3_500, 5_000, exitCode: 0);
            Operation(root, "wait", "Wait for workers", ActivityKind.WaitingForAgents, 2_000, 7_000,
                communication: new(CommunicationKind.Wait, root.Id, [reviewer.Id, builder.Id]));
            AgentState(root, "waiting", 2_000);
            Turn(reviewer, 4_000, complete: true);
            Turn(verifier, 5_000, complete: true, status: "failed");
            Turn(builder, 6_000, complete: true);
            AgentState(root, "running", 7_000);
            Turn(root, 8_000, complete: true);

            Turn(root, 10_000, turn: "turn-2");
            Assign(root, reviewer, "Recheck the patch", 10_250, "turn-2");
            Turn(reviewer, 11_000, turn: "turn-2");
            Operation(reviewer, "second-review", "Recheck", ActivityKind.FileReading, 11_500, 13_000, turn: "turn-2");
            Turn(reviewer, 13_500, complete: true, turn: "turn-2");
            var partial = Child(root, "partial", "Partial telemetry worker");
            Assign(root, partial, "Inspect remaining files", 10_500, "turn-2");
            Discover(partial, 12_000, due: 12_000);
            Add(partial, Event(EventKind.TurnStarted, 12_000) with { TurnId = "partial-turn", ActivityKind = ActivityKind.Turn, Label = "Turn" }, 12_000);
            Request(partial, "unfinished", "Read files", ActivityKind.FileReading, 14_000, 14_000, "partial-turn");
            // Intentionally no completion for the partial worker or second root turn.
        }

        private void Assign(AgentIdentity parent, AgentIdentity child, string message, int at, string turn = "turn-1") =>
            Add(parent, Event(EventKind.Marker, at) with
            {
                TurnId = turn, ActivityKind = ActivityKind.AgentCommunication, Label = "Task assignment",
                Communication = new(CommunicationKind.TaskAssignment, parent.Id, [child.Id], message)
            }, at);

        private void IncompleteTelemetry()
        {
            var lead = Start(Root("Partial telemetry"), 0);
            var child = Child(lead, "partial-worker", "Partial worker");
            Discover(child, 4_000, due: 7_000);
            Turn(child, 4_000, due: 7_000);
            Turn(child, 6_000, complete: true);
            Operation(child, "out-of-order", "Analyze artifacts", ActivityKind.ToolExecution, 4_500, 5_500,
                requestDue: 8_000);
            Request(lead, "missing-result", "Inspect generated files", ActivityKind.FileReading, 2_000, 2_000, "turn-1");
            Add(lead, Event(EventKind.ToolResult, 4_000) with { TurnId = "turn-1", OperationId = "missing-request" }, 4_000);
            Add(lead, new TelemetryEvent(Guid.NewGuid().ToString("N"), "simulation.unknown", EventKind.Unknown, null), 5_000);
            Turn(lead, 9_000, complete: true);
        }

        private AgentIdentity Root(string name, string project = "Demo", string sessionSuffix = "")
        {
            var id = primarySessionId + sessionSuffix;
            return new(id, id, null, name, "coordinator", "root", $"Simulation/{project}", "Simulation", null);
        }

        private static AgentIdentity Child(AgentIdentity parent, string slug, string name) =>
            new($"{parent.Id}-{slug}", parent.SessionId, parent.Id, name, "worker",
                $"{parent.Path}/{slug}", parent.WorkingDirectory, "Simulation", null);

        private AgentIdentity Start(AgentIdentity agent, int at)
        {
            Discover(agent, at, at);
            Turn(agent, at);
            return agent;
        }

        private void Discover(AgentIdentity agent, int at, int due) =>
            Add(agent, Event(EventKind.AgentDiscovered, at) with { Agent = agent }, due);

        private void Turn(AgentIdentity agent, int at, bool complete = false, string turn = "turn-1", int? due = null, string status = "completed") =>
            Add(agent, Event(complete ? EventKind.TurnCompleted : EventKind.TurnStarted, at) with
            {
                TurnId = turn, ActivityKind = ActivityKind.Turn, Label = "Turn",
                StartedAt = complete ? null : epoch + at, EndedAt = complete ? epoch + at : null,
                Status = complete ? status : null
            }, due ?? at);

        private void Operation(AgentIdentity agent, string id, string label, ActivityKind kind, int from, int to,
            int? exitCode = null, string turn = "turn-1", int? requestDue = null,
            IReadOnlyList<ObservedFileAccess>? files = null, AgentCommunication? communication = null)
        {
            Request(agent, id, label, kind, from, requestDue ?? from, turn,
                communication is null ? null : communication with { Result = null });
            Add(agent, Event(EventKind.OperationCompleted, to) with
            {
                TurnId = turn, OperationId = id, ActivityKind = kind, Label = label, EndedAt = epoch + to,
                Status = exitCode is null or 0 ? "completed" : "failed", ExitCode = exitCode, FileAccesses = files,
                Communication = communication
            }, to);
        }

        private void Request(AgentIdentity agent, string id, string label, ActivityKind kind, int at, int due, string turn,
            AgentCommunication? communication = null) =>
            Add(agent, Event(kind == ActivityKind.Response ? EventKind.AgentActivity : EventKind.ToolRequested, at) with
            {
                TurnId = turn, OperationId = id, ActivityKind = kind, Label = label, StartedAt = epoch + at,
                Communication = communication
            }, due);

        private void AgentState(AgentIdentity agent, string status, int at) =>
            Add(agent, Event(EventKind.AgentActivity, at) with { Status = status }, at);

        private void Tokens(AgentIdentity agent, int at, TokenUsage usage) =>
            Add(agent, Event(EventKind.Tokens, at) with
            {
                TurnId = "turn-1", OperationId = "response-1", TokenUsage = usage
            }, at);

        private TelemetryEvent Event(EventKind kind, int at) =>
            new(Guid.NewGuid().ToString("N"), $"simulation.{kind}", kind, epoch + at);

        private void Add(AgentIdentity agent, TelemetryEvent entry, int due) =>
            entries.Add((due, agent, new SourceEvent(entry)));
    }
}
