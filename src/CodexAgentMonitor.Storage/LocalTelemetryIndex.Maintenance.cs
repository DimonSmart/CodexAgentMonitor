using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodexAgentMonitor.Core;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodexAgentMonitor.Storage;

public sealed record IndexRebuildResult(bool Applied, int SessionCount);

public sealed partial class LocalTelemetryIndex
{
    public const int MaximumRetentionDays = 36500;
    private const string RetentionKey = "HistoryRetentionDays";
    private const long MillisecondsPerDay = 86_400_000;

    public async Task<int?> ReadHistoryRetentionAsync(CancellationToken token = default)
    {
        await using var db = await OpenAsync(DataOrigin.Codex, token);
        return await db.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(
            "SELECT Value FROM Settings WHERE Key = @RetentionKey", new { RetentionKey }, cancellationToken: token));
    }

    public Task<int> SetHistoryRetentionAsync(int? days, DateTimeOffset now, CancellationToken token = default)
    {
        if (days is < 1 or > MaximumRetentionDays)
            throw new ArgumentOutOfRangeException(nameof(days));

        return MaintainCodexAsync(async (db, tx) =>
        {
            if (days is null)
                await db.ExecuteAsync(new CommandDefinition("DELETE FROM Settings WHERE Key = @RetentionKey",
                    new { RetentionKey }, tx, cancellationToken: token));
            else
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO Settings(Key, Value) VALUES (@RetentionKey, @Value)
                    ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value
                    """, new { RetentionKey, Value = days.Value.ToString(CultureInfo.InvariantCulture) }, tx,
                    cancellationToken: token));

            var removed = await ApplyRetentionAsync(db, tx, now, token);
            return (removed, true, removed > 0);
        }, token);
    }

    public Task<int> PruneHistoryAsync(DateTimeOffset now, CancellationToken token = default) =>
        MaintainCodexAsync(async (db, tx) =>
        {
            var removed = await ApplyRetentionAsync(db, tx, now, token);
            return (removed, removed > 0, removed > 0);
        }, token);

    public Task<int> DeleteCodexHistoryAsync(CancellationToken token = default) =>
        MaintainCodexAsync(async (db, tx) =>
        {
            var sessions = await db.QueryAsync<string>(new CommandDefinition(
                """
                SELECT Id FROM Sessions
                UNION SELECT json_extract(Checkpoint, '$.Agent.SessionId') FROM SourcePositions
                    WHERE json_extract(Checkpoint, '$.Agent.SessionId') IS NOT NULL
                """, transaction: tx, cancellationToken: token));
            var agents = await db.QueryAsync<string>(new CommandDefinition(
                """
                SELECT Id FROM Agents
                UNION SELECT json_extract(Checkpoint, '$.Agent.Id') FROM SourcePositions
                    WHERE json_extract(Checkpoint, '$.Agent.Id') IS NOT NULL
                """, transaction: tx, cancellationToken: token));
            var count = await db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM Sessions", transaction: tx, cancellationToken: token));
            await ExcludeAsync(db, tx, "session", sessions, token);
            await ExcludeAsync(db, tx, "agent", agents, token);
            await db.ExecuteAsync(new CommandDefinition("""
                DELETE FROM Events;
                DELETE FROM Activities;
                DELETE FROM Agents;
                DELETE FROM Sessions;
                DELETE FROM SourcePositions;
                DELETE FROM Worktrees;
                DELETE FROM Projects;
                """, transaction: tx, cancellationToken: token));
            return (count, true, true);
        }, token);

    public Task<IndexRebuildResult> RebuildCodexAsync(string? sessionId,
        Func<IReadOnlySet<string>, IAsyncEnumerable<TelemetryBatch>> readJournals,
        DateTimeOffset now, CancellationToken token = default) =>
        MaintainCodexAsync(async (db, tx) =>
        {
            CommandDefinition Command(string sql, object? args = null) =>
                new(sql, args, tx, cancellationToken: token);

            await db.ExecuteAsync(Command("""
                CREATE TEMP TABLE MaintenanceSessions (Id TEXT PRIMARY KEY);
                CREATE TEMP TABLE MaintenanceAgents (Id TEXT PRIMARY KEY);
                CREATE TEMP TABLE RebuildEvents (AgentId TEXT, Id TEXT, ByteOffset INTEGER, PRIMARY KEY (AgentId, Id));
                INSERT INTO MaintenanceSessions SELECT Id FROM Sessions WHERE @sessionId IS NULL OR Id = @sessionId;
                """, new { sessionId }));
            if (sessionId is not null &&
                await db.ExecuteScalarAsync<int>(Command("SELECT count(*) FROM MaintenanceSessions")) == 0)
                return (new IndexRebuildResult(false, 0), false, false);

            if (sessionId is null)
                await db.ExecuteAsync(Command("INSERT INTO MaintenanceAgents SELECT Id FROM Agents"));
            else
                await db.ExecuteAsync(Command(FindMaintenanceAgents));

            var indexedAgents = (await db.QueryAsync<string>(Command("SELECT Id FROM MaintenanceAgents")))
                .ToHashSet(StringComparer.Ordinal);
            await db.ExecuteAsync(Command("""
                INSERT INTO RebuildEvents
                    SELECT AgentId, Id, ByteOffset FROM Events WHERE AgentId IN (SELECT Id FROM MaintenanceAgents);
                DELETE FROM SourcePositions WHERE @sessionId IS NULL
                    OR json_extract(Checkpoint, '$.Agent.Id') IN (SELECT Id FROM MaintenanceAgents);
                """, new { sessionId }));
            await db.ExecuteAsync(Command(DeleteMaintenanceRows));
            if (sessionId is null)
                await db.ExecuteAsync(Command("DELETE FROM Worktrees"));

            await foreach (var batch in readJournals(indexedAgents).WithCancellation(token))
            {
                if (batch.Origin != DataOrigin.Codex)
                    throw new ArgumentException("Only Codex journals can be replayed.", nameof(readJournals));
                await WriteBatchAsync(db, tx, batch, token);
            }

            var incomplete = await db.ExecuteScalarAsync<bool>(Command("""
                SELECT EXISTS (
                    SELECT 1 FROM RebuildEvents r
                    WHERE NOT EXISTS (SELECT 1 FROM Events e WHERE e.AgentId = r.AgentId AND e.Id = r.Id)
                        AND NOT (r.ByteOffset IS NOT NULL AND length(r.Id) = 64 AND EXISTS (
                            SELECT 1 FROM Events e WHERE e.AgentId = r.AgentId AND e.ByteOffset = r.ByteOffset
                                AND substr(e.Id, -65) = ':' || r.Id))
                )
                """));
            if (incomplete)
                return (new IndexRebuildResult(false, 0), false, false);

            await db.ExecuteAsync(Command("""
                DROP TABLE RebuildEvents;
                DROP TABLE MaintenanceAgents;
                DROP TABLE MaintenanceSessions;
                """));
            await ApplyRetentionAsync(db, tx, now, token);
            var sessions = await db.ExecuteScalarAsync<int>(Command(
                "SELECT count(*) FROM Sessions WHERE @sessionId IS NULL OR Id = @sessionId", new { sessionId }));
            return (new IndexRebuildResult(true, sessions), true, true);
        }, token);

    private async Task<T> MaintainCodexAsync<T>(
        Func<SqliteConnection, SqliteTransaction, Task<(T Value, bool Commit, bool Notify)>> operation,
        CancellationToken token)
    {
        (T Value, bool Commit, bool Notify) result;
        await writes.WaitAsync(token);
        try
        {
            await using var db = await OpenAsync(DataOrigin.Codex, token);
            await db.ExecuteAsync(new CommandDefinition("PRAGMA secure_delete = ON", cancellationToken: token));
            await using var transaction = db.BeginTransaction();
            result = await operation(db, transaction);
            if (result.Commit)
                await transaction.CommitAsync(token);
        }
        finally
        {
            writes.Release();
        }

        if (result.Notify)
            Updated?.Invoke(new IndexUpdate(DataOrigin.Codex, null, null));
        return result.Value;
    }

    private static async Task<int> ApplyRetentionAsync(SqliteConnection db, SqliteTransaction tx,
        DateTimeOffset now, CancellationToken token)
    {
        CommandDefinition Command(string sql, object? args = null) =>
            new(sql, args, tx, cancellationToken: token);
        var days = await db.QuerySingleOrDefaultAsync<int?>(Command(
            "SELECT Value FROM Settings WHERE Key = @RetentionKey", new { RetentionKey }));
        if (days is null)
            return 0;

        var cutoff = now.ToUnixTimeMilliseconds() - days.Value * MillisecondsPerDay;
        await db.ExecuteAsync(Command("""
            CREATE TEMP TABLE MaintenanceSessions (Id TEXT PRIMARY KEY);
            CREATE TEMP TABLE MaintenanceAgents (Id TEXT PRIMARY KEY);
            INSERT INTO MaintenanceSessions
            SELECT s.Id FROM Sessions s
            WHERE (s.LastObservedAt IS NULL OR s.LastObservedAt < @cutoff)
                AND coalesce((
                    WITH RECURSIVE tree(Id, LastObservedAt) AS (
                        SELECT a.Id, a.LastObservedAt FROM Agents a WHERE a.SessionId = s.Id
                        UNION
                        SELECT a.Id, a.LastObservedAt FROM Agents a JOIN tree ON a.ParentId = tree.Id
                            WHERE a.SessionId IS NULL
                    )
                    SELECT max(LastObservedAt) FROM tree
                ), s.LastObservedAt) < @cutoff;
            """, new { cutoff }));
        var removed = await db.ExecuteScalarAsync<int>(Command("SELECT count(*) FROM MaintenanceSessions"));
        if (removed > 0)
            await db.ExecuteAsync(Command(FindMaintenanceAgents + "\n" + DeleteMaintenanceRows));
        await db.ExecuteAsync(Command("DROP TABLE MaintenanceAgents; DROP TABLE MaintenanceSessions"));
        return removed;
    }

    private const string FindMaintenanceAgents = """
        WITH RECURSIVE tree(Id) AS (
            SELECT Id FROM Agents WHERE SessionId IN (SELECT Id FROM MaintenanceSessions)
            UNION
            SELECT a.Id FROM Agents a JOIN tree ON a.ParentId = tree.Id WHERE a.SessionId IS NULL
        )
        INSERT INTO MaintenanceAgents SELECT Id FROM tree;
        """;

    private const string DeleteMaintenanceRows = """
        DELETE FROM Events WHERE AgentId IN (SELECT Id FROM MaintenanceAgents);
        DELETE FROM Activities WHERE AgentId IN (SELECT Id FROM MaintenanceAgents);
        DELETE FROM Agents WHERE Id IN (SELECT Id FROM MaintenanceAgents);
        DELETE FROM Sessions WHERE Id IN (SELECT Id FROM MaintenanceSessions);
        """;

    private static async Task<bool> IsExcludedAsync(SqliteConnection db, SqliteTransaction tx,
        AgentIdentity agent, CancellationToken token)
    {
        var excluded = await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM ExcludedIdentities
                WHERE (Kind = 'agent' AND Digest IN (@Agent, @Parent)) OR (Kind = 'session' AND Digest = @Session)
            )
            """, new
        {
            Agent = IdentityDigest(agent.Id),
            Parent = agent.ParentId is null ? null : IdentityDigest(agent.ParentId),
            Session = agent.SessionId is null ? null : IdentityDigest(agent.SessionId)
        }, tx, cancellationToken: token));
        if (excluded && agent.ParentId is not null)
            await ExcludeAsync(db, tx, "agent", [agent.Id], token);
        return excluded;
    }

    private static Task ExcludeAsync(SqliteConnection db, SqliteTransaction tx, string kind,
        IEnumerable<string> ids, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("INSERT OR IGNORE INTO ExcludedIdentities VALUES (@Kind, @Digest)",
            ids.Select(id => new { Kind = kind, Digest = IdentityDigest(id) }), tx, cancellationToken: token));

    private static string IdentityDigest(string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
}
