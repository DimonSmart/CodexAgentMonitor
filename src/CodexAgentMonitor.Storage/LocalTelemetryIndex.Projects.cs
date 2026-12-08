using CodexAgentMonitor.Core;
using Dapper;

namespace CodexAgentMonitor.Storage;

public sealed partial class LocalTelemetryIndex
{
    public async Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(DataOrigin origin, CancellationToken token = default)
    {
        await using var db = await OpenAsync(origin, token);
        return (await db.QueryAsync<SessionSummary>(new CommandDefinition("""
            WITH RECURSIVE sessionAgents(SessionId, AgentId) AS (
                SELECT SessionId, Id FROM Agents WHERE SessionId IS NOT NULL
                UNION
                SELECT parent.SessionId, child.Id FROM sessionAgents parent
                JOIN Agents child ON child.ParentId = parent.AgentId WHERE child.SessionId IS NULL
            ), sessionState AS (
                SELECT sa.SessionId,
                    max(a.LastObservedAt) AS LastObservedAt,
                    max(a.Status = @Running) AS HasRunningAgent,
                    max(a.Status = @Waiting) AS HasWaitingAgent,
                    max(a.Status = @AwaitingApproval) AS HasAgentAwaitingApproval,
                    max(a.Status = @Failed OR EXISTS(SELECT 1 FROM Activities f WHERE f.AgentId = a.Id AND f.Status = 'failed')) AS HasErrors,
                    max(EXISTS(SELECT 1 FROM Activities v WHERE v.AgentId = a.Id)) AS HasActivities
                FROM sessionAgents sa JOIN AgentsWithCurrentStatus a ON a.Id = sa.AgentId
                GROUP BY sa.SessionId
            )
            SELECT s.Id, s.Name, project.WorkingDirectory, s.StartedAt,
                max(coalesce(s.LastObservedAt, state.LastObservedAt), coalesce(state.LastObservedAt, s.LastObservedAt)) AS LastObservedAt,
                CASE
                    WHEN root.Status IN (@Running, @Waiting, @AwaitingApproval) THEN root.Status
                    WHEN state.HasRunningAgent = 1 THEN @Running
                    WHEN state.HasAgentAwaitingApproval = 1 THEN @AwaitingApproval
                    WHEN state.HasWaitingAgent = 1 THEN @Waiting
                    ELSE coalesce(root.Status, 0)
                END AS Status, project.Id AS ProjectId, s.Worktree,
                project.Name AS ProjectName, coalesce(project.Hidden, 0) AS ProjectHidden,
                CASE WHEN state.HasErrors = 1 OR state.HasActivities = 1 THEN state.HasErrors END AS HasErrors
            FROM Sessions s
            LEFT JOIN Projects source ON source.Id = s.ProjectId
            LEFT JOIN Projects project ON project.Id = coalesce(source.MergedIntoProjectId, source.Id)
            LEFT JOIN AgentsWithCurrentStatus root ON root.Id = s.RootAgentId
            LEFT JOIN sessionState state ON state.SessionId = s.Id
            LEFT JOIN Settings retention ON retention.Key = @RetentionKey
            WHERE retention.Value IS NULL OR
                max(coalesce(s.LastObservedAt, state.LastObservedAt, @Now),
                    coalesce(state.LastObservedAt, s.LastObservedAt, @Now)) >=
                    @Now - CAST(retention.Value AS INTEGER) * @MillisecondsPerDay
            ORDER BY LastObservedAt DESC, s.Id
            """, new
            {
                AgentStatus.Running, AgentStatus.Waiting, AgentStatus.AwaitingApproval, AgentStatus.Failed,
                RetentionKey, Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), MillisecondsPerDay
            },
            cancellationToken: token))).AsList();
    }

    public Task<bool> RenameProjectAsync(DataOrigin origin, string projectId, string name, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return UpdateProjectAsync(origin, """
            UPDATE Projects SET Name = @Name WHERE Id = @projectId AND MergedIntoProjectId IS NULL
            """, new { projectId, Name = name.Trim() }, token);
    }

    public Task<bool> SetProjectHiddenAsync(DataOrigin origin, string projectId, bool hidden, CancellationToken token = default) =>
        UpdateProjectAsync(origin, """
            UPDATE Projects SET Hidden = @hidden WHERE Id = @projectId AND MergedIntoProjectId IS NULL
            """, new { projectId, hidden }, token);

    public Task<bool> MergeProjectsAsync(DataOrigin origin, string sourceId, string targetId, CancellationToken token = default) =>
        UpdateProjectAsync(origin, """
            WITH mergeTarget(Id) AS MATERIALIZED (
                SELECT target.Id FROM Projects source JOIN Projects target
                WHERE source.Id = @sourceId AND target.Id = @targetId AND source.Id <> target.Id
                    AND source.MergedIntoProjectId IS NULL AND target.MergedIntoProjectId IS NULL
            )
            UPDATE Projects SET MergedIntoProjectId = @targetId
            WHERE (Id = @sourceId OR MergedIntoProjectId = @sourceId)
                AND EXISTS (SELECT 1 FROM mergeTarget)
            """, new { sourceId, targetId }, token);

    private async Task<bool> UpdateProjectAsync(DataOrigin origin, string sql, object parameters, CancellationToken token)
    {
        int changed;
        var gate = origin == DataOrigin.Codex ? writes : simulationWrites;
        await gate.WaitAsync(token);
        try
        {
            await using var db = await OpenAsync(origin, token);
            changed = await db.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: token));
        }
        finally
        {
            gate.Release();
        }

        if (changed > 0)
            Updated?.Invoke(new IndexUpdate(origin, null, null));
        return changed > 0;
    }
}
