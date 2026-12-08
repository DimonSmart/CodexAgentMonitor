using System.Text.Json;
using CodexAgentMonitor.Core;
using Dapper;

namespace CodexAgentMonitor.Storage;

public sealed record SessionCommunication(string Id, string AgentId, string EventId, string? ActivityId, long? At,
    string? RelatedAgentId, string? Status, AgentCommunication Details, string ContentVersion)
{
    public bool CanShowOnTimeline => At.HasValue && ActivityId is not null;
}

public sealed partial class LocalTelemetryIndex
{
    public async Task<IReadOnlyList<SessionCommunication>> ListCommunicationAsync(DataOrigin origin, string sessionId,
        string? agentId = null, CancellationToken token = default)
    {
        await using var db = await OpenAsync(origin, token);
        using var rows = await db.QueryMultipleAsync(new CommandDefinition($"""
            {SessionAgents}
            SELECT e.AgentId, e.Id, e.Kind, e.ActivityId, e.OperationId, e.RelatedAgentId, e.Status,
                CASE WHEN e.Kind = @completed THEN coalesce(act.EndedAt, e.ObservedAt)
                    ELSE e.ObservedAt END AS At, e.Communication,
                (SELECT o.Id FROM Events o
                    WHERE o.AgentId = e.AgentId AND o.OperationId = e.OperationId AND o.Kind = @result
                    ORDER BY o.ObservedAt IS NULL DESC, o.ObservedAt DESC, o.Id DESC LIMIT 1) AS ResultEventId
            FROM Events e JOIN tree ON tree.Id = e.AgentId
            LEFT JOIN Activities act ON act.AgentId = e.AgentId AND act.Id = e.ActivityId
            WHERE e.Communication IS NOT NULL
            ORDER BY e.ObservedAt IS NULL, e.ObservedAt, e.Id;
            SELECT Path FROM Agents WHERE Id = @agentId;
            """, new { sessionId, agentId, completed = EventKind.OperationCompleted, result = EventKind.ToolResult },
            cancellationToken: token));
        var observed = await rows.ReadAsync<CommunicationEvent>();
        var agentPath = await rows.ReadSingleOrDefaultAsync<string>();
        return observed
            .GroupBy(entry => (entry.AgentId,
                Id: entry.OperationId is { } operation ? $"operation:{operation}" : $"event:{entry.Id}"))
            .Where(group => group.Any(entry => entry.Kind != EventKind.ToolResult))
            .Select(group => CombineCommunication(group.Key.Id, group))
            .Where(item => agentId is null || item.AgentId == agentId || item.RelatedAgentId == agentId ||
                Matches(item.Details.Initiator) || item.Details.Recipients.Any(Matches))
            .OrderBy(item => item.At is null).ThenByDescending(item => item.At).ThenBy(item => item.EventId)
            .ToArray();

        bool Matches(string? participant) => participant is not null &&
            (participant == agentId || participant == agentPath);
    }

    private static SessionCommunication CombineCommunication(string id, IEnumerable<CommunicationEvent> group)
    {
        var parts = group.Select(entry => (Entry: entry,
            Details: JsonSerializer.Deserialize<AgentCommunication>(entry.Communication)!)).ToArray();
        var requested = parts.FirstOrDefault(part => part.Entry.Kind == EventKind.ToolRequested).Entry;
        var observations = parts.Where(part => part.Entry.Kind != EventKind.ToolResult)
            .Select(part => part.Entry).ToArray();
        var anchor = requested is { At: not null } ? requested
            : observations.FirstOrDefault(entry => entry.At is not null) ?? observations[0];
        var kind = parts.Where(part => part.Entry.Kind != EventKind.ToolResult)
            .OrderByDescending(part => part.Entry.Kind is EventKind.ToolRequested or EventKind.OperationCompleted)
            .Select(part => part.Details.Kind).FirstOrDefault(value => value != CommunicationKind.Unknown);
        var ordered = parts.Where(part => part.Entry.Kind != EventKind.ToolResult || kind == CommunicationKind.Spawn)
            .OrderByDescending(part => part.Entry.Kind is EventKind.OperationCompleted or EventKind.Marker)
            .ThenByDescending(part => part.Entry.Kind == EventKind.ToolResult).ToArray();
        var initiator = ordered.Select(part => part.Details.Initiator).OfType<string>().FirstOrDefault()
            ?? requested?.AgentId;
        var recipients = ordered.Select(part => part.Details.Recipients)
            .FirstOrDefault(receivers => receivers.Count != 0) ?? [];
        return new(id, anchor.AgentId, anchor.Id, anchor.ActivityId, anchor.At,
            ordered.Select(part => part.Entry.RelatedAgentId).OfType<string>().FirstOrDefault(),
            ordered.Select(part => part.Entry.Status).OfType<string>().FirstOrDefault(),
            new(kind, initiator, recipients,
                ordered.Select(part => part.Details.Message).OfType<string>().FirstOrDefault(),
                ordered.Select(part => part.Details.Result).OfType<string>().FirstOrDefault()),
            string.Join(',', observations.Select(entry => entry.Id).Append(anchor.ResultEventId)));
    }

    private sealed record CommunicationEvent(string AgentId, string Id, EventKind Kind, string? ActivityId,
        string? OperationId, string? RelatedAgentId, string? Status, long? At, string Communication, string? ResultEventId)
    {
        public CommunicationEvent() : this("", "", EventKind.Unknown, null, null, null, null, null, "", null) { }
    }
}
