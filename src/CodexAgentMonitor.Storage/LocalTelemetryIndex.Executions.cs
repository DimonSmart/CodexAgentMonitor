using System.Text.Json;
using CodexAgentMonitor.Core;
using Dapper;

namespace CodexAgentMonitor.Storage;

public sealed partial class LocalTelemetryIndex
{
    public async Task<IReadOnlyList<AgentExecutionSpan>> ListExecutionsAsync(DataOrigin origin, string sessionId,
        IReadOnlyList<AgentSummary> agents, CancellationToken token = default)
    {
        if (agents.Count == 0) return [];
        await using var db = await OpenAsync(origin, token);
        await using var transaction = db.BeginTransaction(deferred: true);
        using var rows = await db.QueryMultipleAsync(new CommandDefinition($"""
            {SessionAgents}
            SELECT a.* FROM Activities a JOIN tree ON tree.Id = a.AgentId
                WHERE a.Kind IN (@turn, @waiting);
            {SessionAgents}
            SELECT e.AgentId, e.Id AS EventId, e.Kind, e.TurnId, e.ObservedAt AS At,
                e.RelatedAgentId, e.Status, e.OperationId, e.Communication
            FROM Events e JOIN tree ON tree.Id = e.AgentId
                WHERE e.Kind IN (@started, @completed, @cancelled, @agentActivity) OR e.Communication IS NOT NULL;
            """, new { sessionId, turn = ActivityKind.Turn, waiting = ActivityKind.WaitingForAgents,
                started = EventKind.TurnStarted, completed = EventKind.TurnCompleted,
                cancelled = EventKind.TurnCancelled, agentActivity = EventKind.AgentActivity },
                transaction, cancellationToken: token));
        var boundaries = (await rows.ReadAsync<Activity>()).AsList();
        var signals = (await rows.ReadAsync<ExecutionSignalRow>()).Select(row => new ExecutionSignal(
            row.AgentId, row.EventId, row.Kind, row.TurnId, row.At, row.RelatedAgentId, row.Status, row.OperationId,
            row.Communication is null ? null : JsonSerializer.Deserialize<AgentCommunication>(row.Communication))).ToArray();
        return AgentExecutionReconstruction.Build(agents, boundaries, signals);
    }

    private sealed class ExecutionSignalRow
    {
        public string AgentId { get; set; } = "";
        public string EventId { get; set; } = "";
        public EventKind Kind { get; set; }
        public string? TurnId { get; set; }
        public long? At { get; set; }
        public string? RelatedAgentId { get; set; }
        public string? Status { get; set; }
        public string? OperationId { get; set; }
        public string? Communication { get; set; }
    }
}
