namespace CodexAgentMonitor.Core;

public enum FileOperationKind { UnknownModification, Read, Write, Create, Delete }

public sealed record ObservedFileAccess(string Path, FileOperationKind Kind, bool HasChanges = false);

public sealed record ObservedFileOperation(string AgentId, string EventId, string? ActivityId, long? ObservedAt,
    ObservedFileAccess Access);

public sealed record FileOperationSummary(string Path, FileOperationKind Kind, int Count, long? LastInteractionAt,
    bool LastInteractionEstimated, bool PotentialConflict, IReadOnlyList<ObservedFileOperation> Changes);
