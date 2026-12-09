using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Storage;

internal static class Schema
{
    internal const int Version = 10;

    internal static readonly string AgentStatusProjection = $"""
        CREATE INDEX OpenWaitsByAgent ON Activities(AgentId, StartedAt)
            WHERE Kind = {(int)ActivityKind.WaitingForAgents} AND EndedAt IS NULL AND IsPoint = 0;
        CREATE VIEW AgentsWithCurrentStatus AS
        SELECT a.Id, a.SessionId, a.ParentId, a.Name, a.Role, a.Path, a.WorkingDirectory,
            a.Client, a.ClientVersion, a.Model, a.Effort, a.StartedAt, a.LastObservedAt, a.TaskName,
            CASE WHEN EXISTS (
                SELECT 1 FROM Activities wait
                WHERE wait.AgentId = a.Id AND wait.Kind = {(int)ActivityKind.WaitingForAgents}
                    AND wait.StartedAt IS NOT NULL AND wait.EndedAt IS NULL AND wait.IsPoint = 0
                    AND (a.StatusAt IS NULL OR wait.StartedAt > a.StatusAt
                        OR (wait.StartedAt = a.StatusAt AND a.Status = {(int)AgentStatus.Running}))
                    AND NOT EXISTS (
                        SELECT 1 FROM Events finish
                        WHERE finish.AgentId = wait.AgentId AND finish.OperationId = substr(wait.Id, length('operation:') + 1)
                            AND finish.Kind IN ({(int)EventKind.ToolResult}, {(int)EventKind.OperationCompleted}))
                    AND NOT EXISTS (
                        SELECT 1 FROM Activities turn
                        WHERE turn.AgentId = wait.AgentId AND turn.Id = 'turn:' || wait.TurnId
                            AND (turn.EndedAt IS NOT NULL OR turn.Status IN ('completed', 'failed', 'cancelled')))
            ) THEN {(int)AgentStatus.Waiting} ELSE a.Status END AS Status
        FROM Agents a;
        """;

    internal const string AddAgentTaskName = """
        ALTER TABLE Agents ADD COLUMN TaskName TEXT;
        """;

    internal const string Migrate7To8 = """
        ALTER TABLE Events ADD COLUMN Communication TEXT;
        CREATE INDEX EventsByAgentCommunication ON Events(AgentId, ObservedAt) WHERE Communication IS NOT NULL;
        DELETE FROM SourcePositions
        WHERE EXISTS (SELECT 1 FROM Events
            WHERE AgentId = json_extract(SourcePositions.Checkpoint, '$.Agent.Id'));
        """;

    internal static readonly string Migrate6To7 = $"""
        UPDATE Events SET FileAccesses = (
            SELECT json_group_array(json_object(
                'Path', json_extract(access.value, '$.Path'),
                'Kind', CASE json_extract(access.value, '$.IsWrite')
                    WHEN 0 THEN {(int)Core.FileOperationKind.Read}
                    ELSE {(int)Core.FileOperationKind.UnknownModification} END))
            FROM json_each(Events.FileAccesses) access
            WHERE json_extract(access.value, '$.IsWrite') = 1 OR (
                json_array_length(Events.FileAccesses) = 1 AND EXISTS (
                    SELECT 1 FROM Activities a
                    WHERE a.AgentId = Events.AgentId AND a.Id = Events.ActivityId AND a.ExitCode = 0))
        ) WHERE FileAccesses IS NOT NULL;
        UPDATE Events SET FileAccesses = NULL WHERE FileAccesses = '[]';
        """;

    internal const string Migrate5To6 = """
        CREATE TABLE ExcludedIdentities (Kind TEXT NOT NULL, Digest TEXT NOT NULL, PRIMARY KEY (Kind, Digest));
        """;

    internal const string Migrate4To5 = """
        ALTER TABLE Projects ADD COLUMN Name TEXT;
        ALTER TABLE Projects ADD COLUMN Hidden INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE Projects ADD COLUMN MergedIntoProjectId TEXT REFERENCES Projects(Id);
        CREATE INDEX ProjectsByMergeTarget ON Projects(MergedIntoProjectId);
        ALTER TABLE Sessions ADD COLUMN Worktree TEXT;
        UPDATE Sessions SET Worktree = (
            SELECT w.Path FROM Worktrees w JOIN Agents a ON a.Id = Sessions.RootAgentId
            WHERE w.ProjectId = Sessions.ProjectId AND (
                a.WorkingDirectory = w.Path
                OR (substr(a.WorkingDirectory, 1, length(w.Path)) = w.Path AND
                    (substr(a.WorkingDirectory, length(w.Path) + 1, 1) IN ('/', char(92))
                     OR substr(w.Path, -1) IN ('/', char(92)))))
            ORDER BY length(w.Path) DESC LIMIT 1
        );
        CREATE INDEX FailedActivitiesByAgent ON Activities(AgentId) WHERE Status = 'failed';
        """;

    internal const string Migrate3To4 = """
        ALTER TABLE Events ADD COLUMN InputTokens INTEGER;
        ALTER TABLE Events ADD COLUMN CachedInputTokens INTEGER;
        ALTER TABLE Events ADD COLUMN OutputTokens INTEGER;
        ALTER TABLE Events ADD COLUMN ReasoningTokens INTEGER;
        ALTER TABLE Events ADD COLUMN FileAccesses TEXT;
        CREATE INDEX EventsByAgentKind ON Events(AgentId, Kind);
        CREATE INDEX SessionsByProject ON Sessions(ProjectId);
        """;

    internal const string Migrate1To2 = """
        ALTER TABLE Projects ADD COLUMN RepositoryDirectory TEXT;
        CREATE TABLE Worktrees (Path TEXT PRIMARY KEY, ProjectId TEXT NOT NULL);
        """;

    internal static readonly string Migrate2To3 = $"""
        ALTER TABLE Events ADD COLUMN ActivityId TEXT;
        ALTER TABLE Events ADD COLUMN Description TEXT;
        ALTER TABLE Events ADD COLUMN Status TEXT;
        ALTER TABLE Events ADD COLUMN ToolName TEXT;
        ALTER TABLE Events ADD COLUMN SyntheticJson TEXT;
        UPDATE Events SET ActivityId = CASE
            WHEN Kind IN ({(int)Core.EventKind.TurnStarted}, {(int)Core.EventKind.TurnCompleted}, {(int)Core.EventKind.TurnCancelled}) THEN 'turn:' || TurnId
            WHEN Kind IN ({(int)Core.EventKind.ToolRequested}, {(int)Core.EventKind.ToolResult}, {(int)Core.EventKind.OperationCompleted}, {(int)Core.EventKind.AgentActivity}) THEN 'operation:' || OperationId
            WHEN Kind = {(int)Core.EventKind.Marker} THEN 'event:' || Id
        END;
        DROP INDEX EventsByAgentTime;
        CREATE INDEX EventsByAgentTime ON Events(AgentId, ObservedAt IS NULL, ObservedAt, Id);
        CREATE INDEX EventsByAgentType ON Events(AgentId, SourceType);
        """;

    internal const string Create = """
        CREATE TABLE Projects (
            Id TEXT PRIMARY KEY, WorkingDirectory TEXT NOT NULL, RepositoryDirectory TEXT,
            Name TEXT, Hidden INTEGER NOT NULL DEFAULT 0, MergedIntoProjectId TEXT REFERENCES Projects(Id)
        );
        CREATE INDEX ProjectsByMergeTarget ON Projects(MergedIntoProjectId);
        CREATE TABLE Worktrees (Path TEXT PRIMARY KEY, ProjectId TEXT NOT NULL);
        CREATE TABLE Sessions (
            Id TEXT PRIMARY KEY, RootAgentId TEXT, Name TEXT, ProjectId TEXT,
            StartedAt INTEGER, LastObservedAt INTEGER, Worktree TEXT
        );
        CREATE INDEX SessionsByLastObserved ON Sessions(LastObservedAt);
        CREATE INDEX SessionsByProject ON Sessions(ProjectId);
        CREATE TABLE Agents (
            Id TEXT PRIMARY KEY, SessionId TEXT, ParentId TEXT, Name TEXT, Role TEXT, TaskName TEXT,
            Path TEXT, WorkingDirectory TEXT, Client TEXT, ClientVersion TEXT, Model TEXT, Effort TEXT,
            StartedAt INTEGER, LastObservedAt INTEGER, Status INTEGER NOT NULL DEFAULT 0, StatusAt INTEGER
        );
        CREATE INDEX AgentsBySession ON Agents(SessionId);
        CREATE INDEX AgentsByParent ON Agents(ParentId);
        CREATE TABLE Events (
            AgentId TEXT NOT NULL, Id TEXT NOT NULL, SourceKey TEXT NOT NULL, ByteOffset INTEGER,
            ByteLength INTEGER, SourceType TEXT NOT NULL, Kind INTEGER NOT NULL, ObservedAt INTEGER,
            TurnId TEXT, OperationId TEXT, RelatedAgentId TEXT, TotalTokens INTEGER,
            ActivityId TEXT, Description TEXT, Status TEXT, ToolName TEXT, SyntheticJson TEXT,
            InputTokens INTEGER, CachedInputTokens INTEGER, OutputTokens INTEGER, ReasoningTokens INTEGER, FileAccesses TEXT,
            Communication TEXT,
            PRIMARY KEY (AgentId, Id)
        );
        CREATE INDEX EventsByAgentTime ON Events(AgentId, ObservedAt IS NULL, ObservedAt, Id);
        CREATE INDEX EventsByOperation ON Events(AgentId, OperationId);
        CREATE INDEX EventsByAgentType ON Events(AgentId, SourceType);
        CREATE INDEX EventsByAgentKind ON Events(AgentId, Kind);
        CREATE INDEX EventsByAgentCommunication ON Events(AgentId, ObservedAt) WHERE Communication IS NOT NULL;
        CREATE TABLE Activities (
            AgentId TEXT NOT NULL, Id TEXT NOT NULL, TurnId TEXT, Kind INTEGER NOT NULL, Label TEXT,
            Status TEXT, StartedAt INTEGER, EndedAt INTEGER, StartExact INTEGER NOT NULL,
            EndExact INTEGER NOT NULL, IsPoint INTEGER NOT NULL, ExitCode INTEGER,
            PRIMARY KEY (AgentId, Id)
        );
        CREATE INDEX ActivitiesByAgentStart ON Activities(AgentId, StartedAt);
        CREATE INDEX ActivitiesByAgentEnd ON Activities(AgentId, EndedAt);
        CREATE INDEX FailedActivitiesByAgent ON Activities(AgentId) WHERE Status = 'failed';
        CREATE TABLE SourcePositions (SourceKey TEXT PRIMARY KEY, Checkpoint TEXT NOT NULL);
        CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
        CREATE TABLE ExcludedIdentities (Kind TEXT NOT NULL, Digest TEXT NOT NULL, PRIMARY KEY (Kind, Digest));
        """;
}

