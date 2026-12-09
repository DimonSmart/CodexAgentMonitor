using System.Security.Cryptography;
using System.Text;
using CodexAgentMonitor.Core;
using Dapper;

namespace CodexAgentMonitor.Storage;

public sealed record SessionEvent(string Id, string AgentId, string? AgentName, string SourceType, EventKind Kind,
    long? ObservedAt, string? Description, string? Status, string? ToolName, string? TurnId, string? OperationId,
    string? RelatedAgentId, long? TotalTokens, string? ActivityId, long? StartedAt, long? EndedAt,
    bool ExactDuration, bool HasOriginal)
{
    public SessionEvent() : this("", "", null, "", EventKind.Unknown, null, null, null, null, null, null, null,
        null, null, null, null, false, false) { }

    public string? AgentParentId { get; init; }
    public string? AgentPath { get; init; }
    public string? AgentTaskName { get; init; }

    public string AgentDisplayName => Core.AgentDisplayName.Resolve(AgentId, AgentParentId, AgentName,
        null, AgentPath, AgentTaskName);

    public long? Duration => StartedAt is { } start && EndedAt is { } end && end >= start ? end - start : null;
    public bool CanShowOnTimeline => ActivityId is not null && (StartedAt is not null || EndedAt is not null);
}

public sealed record EventFilter(string? AgentId = null, string? SourceType = null, string? ToolName = null,
    string? Search = null);

public sealed record EventPage(IReadOnlyList<SessionEvent> Events, int TotalCount);
public sealed record EventFilterOptions(IReadOnlyList<string> SourceTypes, IReadOnlyList<string> ToolNames);
public sealed record ActivityOriginal(string SourceType, string? Json, bool Deferred);

public sealed partial class LocalTelemetryIndex
{
    private const string SessionAgents = """
        WITH RECURSIVE tree(Id) AS (
            SELECT Id FROM Agents WHERE SessionId = @sessionId
            UNION
            SELECT Agents.Id FROM Agents JOIN tree ON Agents.ParentId = tree.Id
        )
        """;

    private const string EventOrder = "e.ObservedAt IS NULL, e.ObservedAt, e.AgentId, e.Id";
    private const string ToolName = """
        coalesce(e.ToolName, (SELECT candidate.ToolName FROM Events candidate
            WHERE candidate.AgentId = e.AgentId AND candidate.OperationId = e.OperationId
                AND candidate.ActivityId = e.ActivityId AND candidate.ToolName IS NOT NULL
            ORDER BY candidate.ToolName LIMIT 1))
        """;
    private const string EventColumns = $"""
        e.Id, e.AgentId, coalesce(a.Name, a.Role, a.Path) AS AgentName, e.SourceType, e.Kind,
        a.ParentId AS AgentParentId, a.Path AS AgentPath, a.TaskName AS AgentTaskName,
        e.ObservedAt, coalesce(e.Description, {ToolName}) AS Description,
        e.Status, {ToolName} AS ToolName, e.TurnId, e.OperationId, e.RelatedAgentId, e.TotalTokens,
        act.Id AS ActivityId, act.StartedAt, act.EndedAt,
        coalesce(act.StartExact AND act.EndExact, 0) AS ExactDuration,
        (e.ByteOffset IS NOT NULL OR e.SyntheticJson IS NOT NULL) AS HasOriginal
        """;
    private const string JoinEventDetails = """
        JOIN Agents a ON a.Id = e.AgentId
        LEFT JOIN Activities act ON act.AgentId = e.AgentId AND act.Id = e.ActivityId
        """;

    private static string? EventToolName(TelemetryEvent entry) => entry.Kind == EventKind.ToolRequested ||
        (entry.Kind == EventKind.OperationCompleted &&
            (entry.SourceType.EndsWith("/McpToolCall", StringComparison.Ordinal) ||
             entry.SourceType.EndsWith("/CollabAgentToolCall", StringComparison.Ordinal))) ? entry.Label : null;

    public async Task<EventPage> ListEventsAsync(DataOrigin origin, string sessionId, EventFilter filter,
        int offset, int count, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        var args = new { sessionId, filter.AgentId, filter.SourceType, filter.ToolName,
            Search = filter.Search?.Trim(), offset, count };
        var filters = new StringBuilder("FROM Events e JOIN tree ON tree.Id = e.AgentId");
        if (!string.IsNullOrEmpty(args.Search))
            filters.Append(" JOIN Agents a ON a.Id = e.AgentId");
        filters.Append(" WHERE 1 = 1");
        if (args.AgentId is not null)
            filters.Append(" AND e.AgentId = @AgentId");
        if (args.SourceType is not null)
            filters.Append(" AND e.SourceType = @SourceType");
        if (args.ToolName is not null)
            filters.Append($" AND {ToolName} = @ToolName");
        if (!string.IsNullOrEmpty(args.Search))
            filters.Append($"""

                 AND (instr(lower(e.SourceType), lower(@Search)) > 0
                     OR instr(lower(e.AgentId), lower(@Search)) > 0
                     OR instr(lower(a.Name), lower(@Search)) > 0
                     OR instr(lower(a.Role), lower(@Search)) > 0
                     OR instr(lower(a.TaskName), lower(@Search)) > 0
                     OR instr(lower(a.Path), lower(@Search)) > 0
                     OR instr(lower(replace(replace(a.TaskName, '_', ' '), '-', ' ')), lower(@Search)) > 0
                     OR instr(lower(replace(replace(a.Path, '_', ' '), '-', ' ')), lower(@Search)) > 0
                     OR instr(lower(e.Description), lower(@Search)) > 0
                     OR instr(lower({ToolName}), lower(@Search)) > 0
                     OR instr(lower(e.Status), lower(@Search)) > 0
                     OR instr(lower(e.TurnId), lower(@Search)) > 0
                     OR instr(lower(e.OperationId), lower(@Search)) > 0
                     OR instr(lower(e.RelatedAgentId), lower(@Search)) > 0)
                """);

        await using var db = await OpenAsync(origin, token);
        await using var transaction = db.BeginTransaction(deferred: true);
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition(
            $"{SessionAgents} SELECT count(*) {filters}", args, transaction, cancellationToken: token));
        if (count == 0 || offset >= total)
            return new EventPage([], total);

        var events = await db.QueryAsync<SessionEvent>(new CommandDefinition($"""
            {SessionAgents}, page AS MATERIALIZED (
                SELECT e.AgentId, e.Id {filters} ORDER BY {EventOrder} LIMIT @count OFFSET @offset
            )
            SELECT {EventColumns}
            FROM page JOIN Events e ON e.AgentId = page.AgentId AND e.Id = page.Id
            {JoinEventDetails}
            ORDER BY {EventOrder}
            """, args, transaction, cancellationToken: token));
        return new EventPage(events.AsList(), total);
    }

    public async Task<IReadOnlyList<SessionEvent>> ListTimelineEventsAsync(DataOrigin origin,
        IReadOnlyList<string> agentIds, long from, long to, CancellationToken token = default)
    {
        if (agentIds.Count == 0) return [];
        await using var db = await OpenAsync(origin, token);
        return (await db.QueryAsync<SessionEvent>(new CommandDefinition($"""
            SELECT {EventColumns} FROM Events e {JoinEventDetails}
            WHERE e.AgentId IN @agentIds AND e.ObservedAt BETWEEN @from AND @to
                AND (e.Kind IN (@marker, @completed, @discovered) OR
                     (e.Communication IS NOT NULL AND e.Kind = @requested))
            ORDER BY e.ObservedAt, e.Id
            """, new { agentIds, from, to, marker = EventKind.Marker, completed = EventKind.TurnCompleted,
                discovered = EventKind.AgentDiscovered, requested = EventKind.ToolRequested }, cancellationToken: token))).AsList();
    }

    public async Task<SessionEvent?> GetEventAsync(DataOrigin origin, string sessionId, string agentId, string eventId,
        CancellationToken token = default)
    {
        await using var db = await OpenAsync(origin, token);
        return await db.QuerySingleOrDefaultAsync<SessionEvent>(new CommandDefinition($"""
            {SessionAgents}
            SELECT {EventColumns} FROM Events e JOIN tree ON tree.Id = e.AgentId
            {JoinEventDetails}
            WHERE e.AgentId = @agentId AND e.Id = @eventId
            """, new { sessionId, agentId, eventId }, cancellationToken: token));
    }

    public async Task<EventFilterOptions> ListEventFilterOptionsAsync(DataOrigin origin, string sessionId,
        CancellationToken token = default)
    {
        await using var db = await OpenAsync(origin, token);
        using var rows = await db.QueryMultipleAsync(new CommandDefinition($"""
            {SessionAgents}
            SELECT DISTINCT e.SourceType FROM Events e JOIN tree ON tree.Id = e.AgentId ORDER BY e.SourceType;
            {SessionAgents}
            SELECT DISTINCT e.ToolName FROM Events e JOIN tree ON tree.Id = e.AgentId
            WHERE e.ToolName IS NOT NULL ORDER BY e.ToolName;
            """, new { sessionId }, cancellationToken: token));
        return new EventFilterOptions((await rows.ReadAsync<string>()).AsList(),
            (await rows.ReadAsync<string>()).AsList());
    }

    public async Task<string?> ReadOriginalEventAsync(DataOrigin origin, string sessionId, string agentId, string eventId,
        CancellationToken token = default)
    {
        await using var db = await OpenAsync(origin, token);
        var source = await db.QuerySingleOrDefaultAsync<EventSource>(new CommandDefinition($"""
            {SessionAgents}
            SELECT e.Id, SourceType, SourceKey, ByteOffset, ByteLength, SyntheticJson
            FROM Events e JOIN tree ON tree.Id = e.AgentId
            WHERE e.AgentId = @agentId AND e.Id = @eventId
            """, new { sessionId, agentId, eventId }, cancellationToken: token));

        return source is null ? null : await ReadOriginalAsync(origin, source, token);
    }

    public async Task<IReadOnlyList<ActivityOriginal>> ReadActivityOriginalsAsync(DataOrigin origin, string sessionId,
        string agentId, string activityId, bool includeLarge, CancellationToken token = default)
    {
        const string operationPrefix = "operation:";
        if (!activityId.StartsWith(operationPrefix, StringComparison.Ordinal))
            return [];
        var operationId = activityId[operationPrefix.Length..];
        EventSource[] sources;
        await using (var db = await OpenAsync(origin, token))
        {
            sources = (await db.QueryAsync<EventSource>(new CommandDefinition($"""
                {SessionAgents}
                SELECT e.Id, SourceType, SourceKey, ByteOffset, ByteLength, SyntheticJson
                FROM Events e JOIN tree ON tree.Id = e.AgentId
                WHERE e.AgentId = @agentId AND e.OperationId = @operationId AND e.ActivityId = @activityId
                    AND e.Kind IN (@request, @result, @completed)
                ORDER BY {EventOrder}
                """, new { sessionId, agentId, activityId, operationId, request = EventKind.ToolRequested,
                    result = EventKind.ToolResult, completed = EventKind.OperationCompleted }, cancellationToken: token))).ToArray();
        }

        const long inlineBudget = 16 * 1024;
        var remaining = inlineBudget;
        var originals = new List<ActivityOriginal>(sources.Length);
        foreach (var source in sources)
        {
            var size = source.ByteLength ?? source.SyntheticJson?.Length ?? 0;
            if (!includeLarge && size > remaining)
            {
                originals.Add(new(source.SourceType, null, Deferred: true));
                continue;
            }

            var json = await ReadOriginalAsync(origin, source, token);
            originals.Add(new(source.SourceType, json, Deferred: false));
            remaining -= size;
        }
        return originals;
    }

    private static async Task<string?> ReadOriginalAsync(DataOrigin origin, EventSource source, CancellationToken token)
    {
        if (origin != DataOrigin.Codex)
            return source.SyntheticJson;
        if (source is not { ByteOffset: >= 0, ByteLength: > 0 } indexed ||
            indexed.ByteLength > Array.MaxLength)
            return null;

        try
        {
            await using var file = new FileStream(indexed.SourceKey, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
            var offset = indexed.ByteOffset.Value;
            var length = indexed.ByteLength.Value;
            if (offset > file.Length - length)
                return null;

            var bytes = new byte[(int)length];
            file.Position = offset;
            await file.ReadExactlyAsync(bytes, token);

            // The final component is the digest of the original record.
            ReadOnlyMemory<byte> record = bytes;
            if (record.Span.StartsWith("\uFEFF"u8))
                record = record[3..];
            var digest = indexed.Id.AsSpan(indexed.Id.LastIndexOf(':') + 1);
            return digest.SequenceEqual(Convert.ToHexString(SHA256.HashData(record.Span)))
                ? Encoding.UTF8.GetString(record.Span)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record EventSource(string Id, string SourceType, string SourceKey, long? ByteOffset, long? ByteLength,
        string? SyntheticJson)
    {
        public EventSource() : this("", "", "", null, null, null) { }
    }
}
