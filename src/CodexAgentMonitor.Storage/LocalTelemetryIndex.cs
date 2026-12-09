using System.Text.Json;
using CodexAgentMonitor.Core;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodexAgentMonitor.Storage;

public sealed record IndexUpdate(DataOrigin Origin, string? SessionId, string? AgentId);

public sealed partial class LocalTelemetryIndex : ITelemetryIndex
{
    private readonly string codex;
    private readonly string simulation;
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly SemaphoreSlim simulationWrites = new(1, 1);

    public LocalTelemetryIndex(string codexPath, string simulationPath)
    {
        if (string.Equals(Path.GetFullPath(codexPath), Path.GetFullPath(simulationPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Codex and simulation must use separate databases.");

        codex = ConnectionString(codexPath);
        simulation = ConnectionString(simulationPath);
    }

    public event Action<IndexUpdate>? Updated;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        foreach (var origin in Enum.GetValues<DataOrigin>())
        {
            await using var db = await OpenAsync(origin, cancellationToken);
            await db.ExecuteScalarAsync<string>(new CommandDefinition("PRAGMA journal_mode = WAL", cancellationToken: cancellationToken));
            await using var transaction = db.BeginTransaction();
            var version = await db.ExecuteScalarAsync<int>(new CommandDefinition("PRAGMA user_version",
                transaction: transaction, cancellationToken: cancellationToken));
            if (version == 0)
                await db.ExecuteAsync(new CommandDefinition($"{Schema.Create}\n{Schema.AgentStatusProjection}\nPRAGMA user_version = {Schema.Version}",
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version == 1)
            {
                await db.ExecuteAsync(new CommandDefinition(Schema.Migrate1To2, transaction: transaction, cancellationToken: cancellationToken));
                var existing = await db.QueryAsync<(string Id, string? WorkingDirectory)>(new CommandDefinition(
                    "SELECT Sessions.Id, coalesce(Agents.WorkingDirectory, Projects.WorkingDirectory) AS WorkingDirectory FROM Sessions LEFT JOIN Agents ON Agents.Id = Sessions.RootAgentId LEFT JOIN Projects ON Projects.Id = Sessions.ProjectId",
                    transaction: transaction, cancellationToken: cancellationToken));
                foreach (var session in existing)
                {
                    var project = ProjectLocation.Resolve(session.WorkingDirectory, origin == DataOrigin.Codex);
                    if (project is null) continue;
                    await SaveProjectAsync(db, transaction, project, cancellationToken);
                    await db.ExecuteAsync(new CommandDefinition("UPDATE Sessions SET ProjectId = @ProjectId WHERE Id = @Id",
                        new { ProjectId = project.Id, session.Id }, transaction, cancellationToken: cancellationToken));
                }
                await db.ExecuteAsync(new CommandDefinition("DELETE FROM Projects WHERE Id NOT IN (SELECT ProjectId FROM Sessions WHERE ProjectId IS NOT NULL); PRAGMA user_version = 2",
                    transaction: transaction, cancellationToken: cancellationToken));
            }
            if (version is 1 or 2)
                await db.ExecuteAsync(new CommandDefinition(Schema.Migrate2To3,
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version is 1 or 2 or 3)
                await db.ExecuteAsync(new CommandDefinition(Schema.Migrate3To4,
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version is >= 1 and <= 4)
                await db.ExecuteAsync(new CommandDefinition(Schema.Migrate4To5,
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version is >= 1 and <= 5)
                await db.ExecuteAsync(new CommandDefinition(Schema.Migrate5To6,
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version is >= 1 and <= 6)
                await db.ExecuteAsync(new CommandDefinition(Schema.Migrate6To7,
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version is >= 1 and <= 7)
                await db.ExecuteAsync(new CommandDefinition(Schema.Migrate7To8,
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version is >= 1 and <= 9)
                await db.ExecuteAsync(new CommandDefinition(Schema.AddAgentTaskName,
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version == 9)
                await db.ExecuteAsync(new CommandDefinition("DROP VIEW AgentsWithCurrentStatus; DROP INDEX OpenWaitsByAgent;",
                    transaction: transaction, cancellationToken: cancellationToken));
            if (version is >= 1 and <= 9)
                await db.ExecuteAsync(new CommandDefinition($"{Schema.AgentStatusProjection}\nPRAGMA user_version = {Schema.Version}",
                    transaction: transaction, cancellationToken: cancellationToken));
            else if (version != 0 && version != Schema.Version)
                throw new InvalidOperationException("The local index uses an unsupported schema version.");
            await transaction.CommitAsync(cancellationToken);
        }
    }

    public async Task<SourceCheckpoint?> ReadCheckpointAsync(string sourceKey, CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(DataOrigin.Codex, cancellationToken);
        var checkpoint = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT Checkpoint FROM SourcePositions WHERE SourceKey = @sourceKey", new { sourceKey },
            cancellationToken: cancellationToken));
        return checkpoint is null ? null : JsonSerializer.Deserialize<SourceCheckpoint>(checkpoint);
    }

    public async Task ClearSimulationAsync(CancellationToken cancellationToken = default)
    {
        await simulationWrites.WaitAsync(cancellationToken);
        try
        {
            await using var db = await OpenAsync(DataOrigin.Simulation, cancellationToken);
            await using var transaction = db.BeginTransaction();
            await db.ExecuteAsync(new CommandDefinition("PRAGMA defer_foreign_keys = ON",
                transaction: transaction, cancellationToken: cancellationToken));
            var tables = await db.QueryAsync<string>(new CommandDefinition("""
                SELECT name FROM sqlite_schema WHERE type = 'table'
                    AND substr(name, 1, 7) <> 'sqlite_' AND name NOT IN ('Settings', 'Projects')
                """, transaction: transaction, cancellationToken: cancellationToken));
            foreach (var table in tables)
            {
                var name = table.Replace("\"", "\"\"");
                await db.ExecuteAsync(new CommandDefinition($"DELETE FROM \"{name}\"",
                    transaction: transaction, cancellationToken: cancellationToken));
            }
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            simulationWrites.Release();
        }

        Updated?.Invoke(new IndexUpdate(DataOrigin.Simulation, null, null));
    }

    public async Task CommitAsync(TelemetryBatch batch, CancellationToken cancellationToken = default)
    {
        var changed = false;
        var gate = batch.Origin == DataOrigin.Codex ? writes : simulationWrites;
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await OpenAsync(batch.Origin, cancellationToken);
            await using var transaction = db.BeginTransaction();
            changed = await WriteBatchAsync(db, transaction, batch, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }

        if (changed && batch.Agent is { } saved)
            Updated?.Invoke(new IndexUpdate(batch.Origin, saved.SessionId, saved.Id));
    }


    private static async Task<bool> WriteBatchAsync(SqliteConnection db, SqliteTransaction transaction,
        TelemetryBatch batch, CancellationToken cancellationToken)
    {
        var changed = false;
        CommandDefinition Command(string sql, object args) => new(sql, args, transaction, cancellationToken: cancellationToken);

        var excluded = batch.Origin == DataOrigin.Codex && batch.Agent is { } identity &&
            await IsExcludedAsync(db, transaction, identity, cancellationToken);

        if (!excluded && batch.Agent is { } agent && batch.Events.Count > 0)
        {
            foreach (var sourceEvent in batch.Events)
            {
                var entry = sourceEvent.Event;
                var activity = Activity.FromEvent(agent.Id, entry);
                var communication = entry.Communication is { } observedCommunication
                    ? JsonSerializer.Serialize(batch.Origin == DataOrigin.Simulation ? observedCommunication
                        : observedCommunication with { Message = null, Result = null })
                    : null;
                if (batch.Origin == DataOrigin.Codex && sourceEvent.Offset is { } offset &&
                    entry.Id.IndexOf(':') is > 0 and var separator)
                {
                    // The former index stored one row per digest. Its offset identifies the
                    // occurrence to replace while the journal is replayed.
                    var digest = entry.Id[(separator + 1)..];
                    await db.ExecuteAsync(Command("""
                        DELETE FROM Activities WHERE AgentId = @AgentId AND Id = 'event:' || @digest
                            AND EXISTS (SELECT 1 FROM Events
                                WHERE AgentId = @AgentId AND Id = @digest AND ByteOffset = @offset);
                        DELETE FROM Events WHERE AgentId = @AgentId AND Id = @digest AND ByteOffset = @offset;
                        """, new { AgentId = agent.Id, digest, offset }));
                }
                var count = await db.ExecuteAsync(Command("""
                    INSERT INTO Events(AgentId, Id, SourceKey, ByteOffset, ByteLength, SourceType,
                        Kind, ObservedAt, TurnId, OperationId, RelatedAgentId, TotalTokens,
                        ActivityId, Description, Status, ToolName, SyntheticJson,
                        InputTokens, CachedInputTokens, OutputTokens, ReasoningTokens, FileAccesses, Communication)
                    VALUES (@AgentId, @Id, @SourceKey, @Offset, @Length, @SourceType,
                        @Kind, @ObservedAt, @TurnId, @OperationId, @RelatedAgentId, @TotalTokens,
                        @ActivityId, @Label, @Status, @ToolName, @SyntheticJson,
                        @Input, @CachedInput, @Output, @Reasoning, @FileAccesses, @communication)
                    ON CONFLICT(AgentId, Id) DO NOTHING
                    """, new
                {
                    AgentId = agent.Id, entry.Id, batch.SourceKey, sourceEvent.Offset, sourceEvent.Length,
                    entry.SourceType, entry.Kind, entry.ObservedAt, entry.TurnId, entry.OperationId,
                    entry.RelatedAgentId, TotalTokens = entry.TokenUsage?.Total ?? entry.TotalTokens,
                    entry.Label, entry.Status, ActivityId = activity?.Id,
                    Input = entry.TokenUsage?.Input, CachedInput = entry.TokenUsage?.CachedInput,
                    Output = entry.TokenUsage?.Output, Reasoning = entry.TokenUsage?.Reasoning,
                    FileAccesses = entry.FileAccesses is { Count: > 0 } ? JsonSerializer.Serialize(entry.FileAccesses) : null,
                    ToolName = EventToolName(entry),
                    communication,
                    SyntheticJson = batch.Origin == DataOrigin.Simulation ? JsonSerializer.Serialize(entry) : null
                }));
                if (count == 0)
                {
                    if (sourceEvent.Offset is not null)
                    {
                        var enriched = communication is not null && await db.ExecuteAsync(Command("""
                            UPDATE Events SET Communication = @communication, ActivityId = @ActivityId,
                                ObservedAt = @ObservedAt, Kind = @Kind
                            WHERE AgentId = @AgentId AND Id = @Id AND Communication IS NULL
                            """, new { AgentId = agent.Id, entry.Id, communication, ActivityId = activity?.Id,
                                entry.ObservedAt, entry.Kind })) != 0;
                        if (enriched && activity is not null)
                            await SaveActivityAsync(db, transaction, activity, cancellationToken);
                        changed |= enriched;
                        // A moved journal can restore the source reference after the original path disappears.
                        await db.ExecuteAsync(Command("""
                            UPDATE Events SET SourceKey = @SourceKey, ByteOffset = @Offset, ByteLength = @Length,
                                Description = @Label, Status = @Status, ToolName = @ToolName
                            WHERE AgentId = @AgentId AND Id = @Id
                            """, new { AgentId = agent.Id, entry.Id, batch.SourceKey, sourceEvent.Offset,
                                sourceEvent.Length, entry.Label, entry.Status, ToolName = EventToolName(entry) }));
                    }
                    continue;
                }

                changed = true;
                await SaveAgentAsync(db, transaction, agent, entry, batch.Origin, cancellationToken);
                if (activity is not null)
                    await SaveActivityAsync(db, transaction, activity, cancellationToken);
            }
        }

        if (batch.Checkpoint is { } checkpoint)
        {
            if (excluded && checkpoint.Agent is { } owner)
            {
                checkpoint = checkpoint with
                {
                    Agent = new AgentIdentity(owner.Id, owner.SessionId, owner.ParentId,
                        null, null, null, null, null, null),
                    CurrentTurnId = null
                };
            }
            await db.ExecuteAsync(Command("""
                INSERT INTO SourcePositions(SourceKey, Checkpoint) VALUES (@SourceKey, @Checkpoint)
                ON CONFLICT(SourceKey) DO UPDATE SET Checkpoint = excluded.Checkpoint
                """, new { batch.SourceKey, Checkpoint = JsonSerializer.Serialize(checkpoint) }));
        }
        return changed;
    }

    public async Task<IReadOnlyList<AgentSummary>> ListAgentsAsync(DataOrigin origin, string sessionId,
        CancellationToken token = default)
    {
        await using var db = await OpenAsync(origin, token);
        return (await db.QueryAsync<AgentSummary>(new CommandDefinition("""
            WITH RECURSIVE tree(Id) AS (
                SELECT Id FROM Agents WHERE SessionId = @sessionId
                UNION
                SELECT Agents.Id FROM Agents JOIN tree ON Agents.ParentId = tree.Id
            )
            SELECT a.* FROM AgentsWithCurrentStatus a JOIN tree USING(Id)
            ORDER BY StartedAt IS NULL, StartedAt, Id
            """, new { sessionId }, cancellationToken: token))).AsList();
    }

    public async Task<IReadOnlyList<Activity>> ListActivitiesAsync(DataOrigin origin, IReadOnlyList<string> agentIds,
        long from, long to, CancellationToken token = default)
    {
        if (agentIds.Count == 0)
            return [];

        await using var db = await OpenAsync(origin, token);
        return (await db.QueryAsync<Activity>(new CommandDefinition("""
            WITH visible AS (
                SELECT a.*, CASE WHEN a.EndedAt IS NULL AND a.IsPoint = 0 AND a.Id LIKE 'operation:%'
                    AND NOT EXISTS (SELECT 1 FROM Events finish
                        WHERE finish.AgentId = a.AgentId AND finish.OperationId = substr(a.Id, 11)
                        AND finish.ActivityId = a.Id
                        AND finish.Kind IN (@toolResult, @operationCompleted))
                    THEN (SELECT max(progress.ObservedAt) FROM Events progress
                        WHERE progress.AgentId = a.AgentId AND progress.OperationId = substr(a.Id, 11)
                        AND progress.ActivityId = a.Id
                        AND progress.Kind = @agentActivity AND progress.Status IN ('running', 'waiting'))
                    END AS ConfirmedThrough
                FROM Activities a WHERE a.AgentId IN @agentIds
            )
            SELECT * FROM visible
            WHERE (StartedAt IS NOT NULL AND EndedAt IS NOT NULL
                    AND min(StartedAt, EndedAt) <= @to AND max(StartedAt, EndedAt) >= @from)
                OR (EndedAt IS NULL AND StartedAt BETWEEN @from AND @to)
                OR (EndedAt IS NULL AND StartedAt <= @to AND ConfirmedThrough >= @from
                    AND ConfirmedThrough >= StartedAt)
                OR (StartedAt IS NULL AND EndedAt BETWEEN @from AND @to)
            ORDER BY coalesce(StartedAt, EndedAt), Id
            """, new { agentIds, from, to, toolResult = EventKind.ToolResult, operationCompleted = EventKind.OperationCompleted,
                agentActivity = EventKind.AgentActivity }, cancellationToken: token))).AsList();
    }

    public async Task<Activity?> GetActivityAsync(DataOrigin origin, string agentId, string activityId,
        CancellationToken token = default)
    {
        await using var db = await OpenAsync(origin, token);
        return await db.QuerySingleOrDefaultAsync<Activity>(new CommandDefinition(
            "SELECT * FROM Activities WHERE AgentId = @agentId AND Id = @activityId",
            new { agentId, activityId }, cancellationToken: token));
    }

    private static async Task SaveAgentAsync(SqliteConnection db, SqliteTransaction transaction, AgentIdentity agent,
        TelemetryEvent entry, DataOrigin origin, CancellationToken token)
    {
        CommandDefinition Command(string sql, object args) => new(sql, args, transaction, cancellationToken: token);
        var status = entry.Kind switch
        {
            EventKind.TurnStarted => AgentStatus.Running,
            EventKind.TurnCancelled => AgentStatus.Cancelled,
            EventKind.TurnCompleted when entry.Status == "failed" => AgentStatus.Failed,
            EventKind.TurnCompleted => AgentStatus.Idle,
            EventKind.AgentActivity when entry.Status == "waiting" => AgentStatus.Waiting,
            EventKind.AgentActivity when entry.Status == "running" => AgentStatus.Running,
            _ => AgentStatus.Unknown
        };
        var at = entry.ObservedAt ?? entry.EndedAt ?? entry.StartedAt;
        var statusAt = entry.Kind switch
        {
            EventKind.TurnStarted => entry.StartedAt ?? at,
            EventKind.TurnCompleted or EventKind.TurnCancelled => entry.EndedAt ?? entry.ObservedAt,
            _ => at
        };
        await db.ExecuteAsync(Command("""
            INSERT INTO Agents(Id, SessionId, ParentId, Name, Role, TaskName, Path, WorkingDirectory, Client,
                ClientVersion, Model, Effort, StartedAt, LastObservedAt, Status, StatusAt)
            VALUES (@Id, @SessionId, @ParentId, @Name, @Role, @TaskName, @Path, @WorkingDirectory, @Client,
                @ClientVersion, @Model, @Effort, @FirstObserved, @At, @Status, @StatusAt)
            ON CONFLICT(Id) DO UPDATE SET
                SessionId = coalesce(excluded.SessionId, Agents.SessionId),
                ParentId = coalesce(excluded.ParentId, Agents.ParentId),
                Name = coalesce(excluded.Name, Agents.Name),
                TaskName = coalesce(excluded.TaskName, Agents.TaskName),
                Role = coalesce(excluded.Role, Agents.Role),
                Path = coalesce(excluded.Path, Agents.Path),
                WorkingDirectory = coalesce(excluded.WorkingDirectory, Agents.WorkingDirectory),
                Client = coalesce(excluded.Client, Agents.Client),
                ClientVersion = coalesce(excluded.ClientVersion, Agents.ClientVersion),
                Model = coalesce(excluded.Model, Agents.Model),
                Effort = coalesce(excluded.Effort, Agents.Effort),
                StartedAt = min(coalesce(Agents.StartedAt, excluded.StartedAt), coalesce(excluded.StartedAt, Agents.StartedAt)),
                LastObservedAt = max(coalesce(Agents.LastObservedAt, excluded.LastObservedAt),
                    coalesce(excluded.LastObservedAt, Agents.LastObservedAt)),
                Status = CASE WHEN excluded.StatusAt IS NOT NULL AND
                    (Agents.StatusAt IS NULL OR excluded.StatusAt >= Agents.StatusAt)
                    THEN excluded.Status ELSE Agents.Status END,
                StatusAt = max(coalesce(Agents.StatusAt, excluded.StatusAt), coalesce(excluded.StatusAt, Agents.StatusAt))
            """, new
        {
            agent.Id, agent.SessionId, agent.ParentId, agent.Name, agent.Role, agent.TaskName, agent.Path, agent.WorkingDirectory,
            agent.Client, agent.ClientVersion, entry.Model, entry.Effort, At = at, Status = status,
            FirstObserved = entry.StartedAt ?? at, StatusAt = status == AgentStatus.Unknown ? null : statusAt
        }));

        if (agent.SessionId is null)
            return;

        var root = agent.ParentId is null;
        var cwd = root ? agent.WorkingDirectory : null;
        var project = ProjectLocation.Resolve(cwd, origin == DataOrigin.Codex);
        var projectId = project?.Id;
        if (project is not null)
            await SaveProjectAsync(db, transaction, project, token);

        await db.ExecuteAsync(Command("""
            INSERT INTO Sessions(Id, RootAgentId, Name, ProjectId, StartedAt, LastObservedAt, Worktree)
            VALUES (@Id, @RootAgentId, @Name, @projectId, @FirstObserved, @At, @Worktree)
            ON CONFLICT(Id) DO UPDATE SET
                Name = coalesce(excluded.Name, Sessions.Name),
                RootAgentId = coalesce(excluded.RootAgentId, Sessions.RootAgentId),
                ProjectId = coalesce(excluded.ProjectId, Sessions.ProjectId),
                Worktree = coalesce(excluded.Worktree, Sessions.Worktree),
                StartedAt = min(coalesce(Sessions.StartedAt, excluded.StartedAt), coalesce(excluded.StartedAt, Sessions.StartedAt)),
                LastObservedAt = max(coalesce(Sessions.LastObservedAt, excluded.LastObservedAt),
                    coalesce(excluded.LastObservedAt, Sessions.LastObservedAt))
            """, new
        {
            Id = agent.SessionId, RootAgentId = root ? agent.Id : null, Name = root ? agent.Name : null,
            projectId, Worktree = project?.Worktree, FirstObserved = entry.StartedAt ?? at, At = at
        }));
    }

    private static async Task SaveActivityAsync(SqliteConnection db, SqliteTransaction transaction, Activity activity,
        CancellationToken token)
    {
        CommandDefinition Command(string sql, Activity value) => new(sql, value, transaction, cancellationToken: token);
        var previous = await db.QuerySingleOrDefaultAsync<Activity>(Command(
            "SELECT * FROM Activities WHERE AgentId = @AgentId AND Id = @Id", activity));
        await db.ExecuteAsync(Command("""
            INSERT INTO Activities(AgentId, Id, TurnId, Kind, Label, Status, StartedAt, EndedAt,
                StartExact, EndExact, IsPoint, ExitCode)
            VALUES (@AgentId, @Id, @TurnId, @Kind, @Label, @Status, @StartedAt, @EndedAt,
                @StartExact, @EndExact, @IsPoint, @ExitCode)
            ON CONFLICT(AgentId, Id) DO UPDATE SET TurnId = excluded.TurnId, Kind = excluded.Kind,
                Label = excluded.Label, Status = excluded.Status, StartedAt = excluded.StartedAt,
                EndedAt = excluded.EndedAt, StartExact = excluded.StartExact, EndExact = excluded.EndExact,
                ExitCode = excluded.ExitCode
            """, previous?.Merge(activity) ?? activity));
    }

    private async Task<SqliteConnection> OpenAsync(DataOrigin origin, CancellationToken token)
    {
        var db = new SqliteConnection(origin switch
        {
            DataOrigin.Codex => codex,
            DataOrigin.Simulation => simulation,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        });
        try
        {
            await db.OpenAsync(token);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static string ConnectionString(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
    }

    private static async Task SaveProjectAsync(SqliteConnection db, SqliteTransaction transaction,
        ProjectLocation project, CancellationToken token)
    {
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO Projects(Id, WorkingDirectory, RepositoryDirectory) VALUES (@Id, @Root, @RepositoryDirectory)
            ON CONFLICT(Id) DO UPDATE SET WorkingDirectory = excluded.WorkingDirectory,
                RepositoryDirectory = excluded.RepositoryDirectory;
            INSERT INTO Worktrees(Path, ProjectId) VALUES (@Worktree, @Id)
            ON CONFLICT(Path) DO UPDATE SET ProjectId = excluded.ProjectId;
            """, project, transaction, cancellationToken: token));
    }
}
