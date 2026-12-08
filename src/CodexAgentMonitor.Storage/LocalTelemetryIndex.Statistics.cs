using System.Text.Json;
using CodexAgentMonitor.Core;
using Dapper;

namespace CodexAgentMonitor.Storage;

public sealed partial class LocalTelemetryIndex
{
    public Task<StatisticsSnapshot> ReadSessionStatisticsAsync(DataOrigin origin, string sessionId,
        CancellationToken token = default) => ReadStatisticsAsync(origin, "SessionId = @scopeId", sessionId, token);

    public Task<StatisticsSnapshot> ReadProjectStatisticsAsync(DataOrigin origin, string projectId,
        CancellationToken token = default) => ReadStatisticsAsync(origin,
            """
            SessionId IN (SELECT s.Id FROM Sessions s JOIN Projects p ON p.Id = s.ProjectId
                WHERE coalesce(p.MergedIntoProjectId, p.Id) = @scopeId)
            """, projectId, token);

    private async Task<StatisticsSnapshot> ReadStatisticsAsync(DataOrigin origin, string seedPredicate, string scopeId,
        CancellationToken token)
    {
        await using var db = await OpenAsync(origin, token);
        await using var transaction = db.BeginTransaction(deferred: true);
        var scope = $"""
            WITH RECURSIVE tree(Id) AS (
                SELECT Id FROM Agents WHERE {seedPredicate}
                UNION
                SELECT Agents.Id FROM Agents JOIN tree ON Agents.ParentId = tree.Id
            )
            """;
        using var rows = await db.QueryMultipleAsync(new CommandDefinition($"""
            {scope} SELECT a.* FROM AgentsWithCurrentStatus a JOIN tree USING(Id);
            {scope} SELECT a.* FROM tree JOIN Activities a ON a.AgentId = tree.Id;
            {scope} SELECT e.AgentId, e.ActivityId AS OperationId,
                coalesce(min(CASE WHEN e.SourceType = 'event_msg/item_completed/McpToolCall'
                        AND substr(e.ToolName, 1, 5) = 'mcp__' THEN e.ToolName END),
                    min(CASE WHEN e.Kind = @requested THEN e.ToolName END), min(e.ToolName),
                    min(CASE e.SourceType
                        WHEN 'event_msg/item_completed/CommandExecution' THEN 'Command'
                        WHEN 'event_msg/item_completed/FileChange' THEN 'File change'
                        WHEN 'event_msg/item_completed/Extension' THEN 'Extension'
                    END)) AS Name,
                max(e.Kind IN (@result, @completed)) AS CompletionObserved
            FROM tree JOIN Events e ON e.AgentId = tree.Id
            WHERE e.ActivityId IS NOT NULL AND (
                e.Kind IN (@requested, @result) OR
                e.SourceType IN ('event_msg/item_completed/CommandExecution', 'event_msg/item_completed/FileChange',
                    'event_msg/item_completed/McpToolCall', 'event_msg/item_completed/CollabAgentToolCall',
                    'event_msg/item_completed/Extension'))
            GROUP BY e.AgentId, e.ActivityId;
            {scope} SELECT e.AgentId, e.OperationId AS ResponseId, e.ObservedAt,
                e.SourceType = 'event_msg/token_count' AS Cumulative,
                e.InputTokens, e.CachedInputTokens, e.OutputTokens, e.ReasoningTokens, e.TotalTokens
            FROM tree JOIN Events e ON e.AgentId = tree.Id WHERE e.Kind = @tokens
            ORDER BY e.ObservedAt DESC, e.Id;
            {scope} SELECT e.AgentId, e.Id, e.ActivityId, e.ObservedAt, e.FileAccesses FROM tree JOIN Events e ON e.AgentId = tree.Id
            WHERE e.FileAccesses IS NOT NULL;
            {scope} SELECT DISTINCT e.AgentId, e.ObservedAt FROM tree JOIN Events e ON e.AgentId = tree.Id
            WHERE e.ObservedAt IS NOT NULL;
            """, new { scopeId, requested = EventKind.ToolRequested, result = EventKind.ToolResult,
                completed = EventKind.OperationCompleted, tokens = EventKind.Tokens },
            transaction, cancellationToken: token));
        var agents = (await rows.ReadAsync<AgentSummary>()).AsList();
        var activities = (await rows.ReadAsync<Activity>()).AsList();
        var calls = (await rows.ReadAsync<ObservedToolCall>()).AsList();
        var tokens = (await rows.ReadAsync<TokenRow>()).Select(row => new TokenReading(row.AgentId, row.ResponseId,
            row.ObservedAt, row.Cumulative, new(row.InputTokens, row.CachedInputTokens, row.OutputTokens,
                row.ReasoningTokens, row.TotalTokens))).ToArray();
        var files = (await rows.ReadAsync<(string AgentId, string Id, string? ActivityId, long? ObservedAt, string FileAccesses)>())
            .SelectMany(row => (JsonSerializer.Deserialize<ObservedFileAccess[]>(row.FileAccesses) ?? [])
                .Select(access => new ObservedFileOperation(row.AgentId, row.Id, row.ActivityId, row.ObservedAt, access)))
            .ToArray();
        var eventTimes = (await rows.ReadAsync<ObservedEventTime>()).AsList();
        return new(agents, activities, calls, tokens, files, eventTimes);
    }

    private sealed record TokenRow(string AgentId, string? ResponseId, long? ObservedAt, bool Cumulative, long? InputTokens,
        long? CachedInputTokens, long? OutputTokens, long? ReasoningTokens, long? TotalTokens)
    {
        public TokenRow() : this("", null, null, false, null, null, null, null, null) { }
    }
}

