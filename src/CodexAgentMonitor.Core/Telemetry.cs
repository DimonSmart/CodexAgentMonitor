namespace CodexAgentMonitor.Core;

public enum DataOrigin { Codex, Simulation }

public enum EventKind
{
    Unknown, AgentDiscovered, TurnStarted, TurnCompleted, TurnCancelled, TurnContext,
    ToolRequested, ToolResult, OperationCompleted, Marker, AgentActivity, Tokens
}

public enum ActivityKind
{
    Unknown, Turn, ToolExecution, CommandExecution, FileEditing, AgentCommunication,
    WaitingForAgents, Response, ContextCompaction, AgentActivity, FileReading, Tests, ModelInference
}

public enum Confidence { Unknown, Estimated, Exact }

public enum AgentStatus { Unknown, Running, Waiting, AwaitingApproval, Idle, Completed, Failed, Cancelled, Closed }

public sealed record AgentIdentity(
    string Id, string? SessionId, string? ParentId, string? Name, string? Role,
    string? Path, string? WorkingDirectory, string? Client, string? ClientVersion)
{
    public string? TaskName { get; init; }
}

public sealed record TelemetryEvent(string Id, string SourceType, EventKind Kind, long? ObservedAt)
{
    public AgentIdentity? Agent { get; init; }
    public string? ReportedAgentId { get; init; }
    public string? TurnId { get; init; }
    public string? OperationId { get; init; }
    public ActivityKind ActivityKind { get; init; }
    public string? Label { get; init; }
    public string? Status { get; init; }
    public long? StartedAt { get; init; }
    public long? EndedAt { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? RelatedAgentId { get; init; }
    public long? TotalTokens { get; init; }
    public TokenUsage? TokenUsage { get; init; }
    public IReadOnlyList<ObservedFileAccess>? FileAccesses { get; init; }
    public AgentCommunication? Communication { get; init; }
    public int? ExitCode { get; init; }
}

public sealed record SourceCheckpoint(long Offset, string Fingerprint, AgentIdentity? Agent,
    string? CurrentTurnId, bool OwnTurnStarted, string? RecordChain = null,
    DateTime? FileCreatedAt = null, DateTime? FileWrittenAt = null, long? ObservedLength = null);

public sealed record SourceEvent(TelemetryEvent Event, long? Offset = null, long? Length = null);

public sealed record TelemetryBatch(DataOrigin Origin, string SourceKey, AgentIdentity? Agent,
    IReadOnlyList<SourceEvent> Events, SourceCheckpoint? Checkpoint = null);

public interface ITelemetrySource
{
    IAsyncEnumerable<TelemetryBatch> ReadAsync(CancellationToken cancellationToken);
}

public interface ITelemetryIndex
{
    Task<SourceCheckpoint?> ReadCheckpointAsync(string sourceKey, CancellationToken cancellationToken);
    Task CommitAsync(TelemetryBatch batch, CancellationToken cancellationToken);
}

