namespace CodexAgentMonitor.Core;

public sealed record SessionSummary(string Id, string? Name, string? WorkingDirectory,
    long? StartedAt, long? LastObservedAt, AgentStatus Status, string? ProjectId, string? Worktree)
{
    public SessionSummary() : this("", null, null, null, null, AgentStatus.Unknown, null, null) { }

    public string? ProjectName { get; init; }
    public bool ProjectHidden { get; init; }
    public bool? HasErrors { get; init; }
    public bool IsActive => Status is AgentStatus.Running or AgentStatus.Waiting or AgentStatus.AwaitingApproval;
    public bool IsFinished => Status is AgentStatus.Idle or AgentStatus.Completed or AgentStatus.Failed
        or AgentStatus.Cancelled or AgentStatus.Closed;

    public string ProjectDisplayName
    {
        get
        {
            if (ProjectName is not null)
                return ProjectName;
            if (WorkingDirectory is null)
                return "N/A";
            var path = WorkingDirectory.TrimEnd('/', '\\');
            var separator = path.LastIndexOfAny(['/', '\\']);
            return path.Length == 0 ? WorkingDirectory : path[(separator + 1)..];
        }
    }
}

public sealed record AgentSummary(string Id, string? SessionId, string? ParentId, string? Name,
    string? Role, string? Path, string? WorkingDirectory, string? Client, string? ClientVersion,
    string? Model, string? Effort, long? StartedAt, long? LastObservedAt, AgentStatus Status)
{
    public AgentSummary() : this("", null, null, null, null, null, null, null, null, null, null,
        null, null, AgentStatus.Unknown) { }
}

public sealed record Activity(string AgentId, string Id, string? TurnId, ActivityKind Kind, string? Label,
    string? Status, long? StartedAt, long? EndedAt, bool StartExact, bool EndExact, bool IsPoint,
    int? ExitCode)
{
    public Activity() : this("", "", null, ActivityKind.Unknown, null, null, null, null, false, false, false,
        null) { }

    public long? ConfirmedThrough { get; init; }

    public Confidence Confidence => (StartedAt, EndedAt) switch
    {
        (not null, not null) when StartExact && EndExact && EndedAt >= StartedAt => Confidence.Exact,
        (not null, not null) when EndedAt >= StartedAt => Confidence.Estimated,
        _ => Confidence.Unknown
    };

    public static Activity? FromEvent(string agentId, TelemetryEvent entry)
    {
        var id = entry.Kind switch
        {
            EventKind.TurnStarted or EventKind.TurnCompleted or EventKind.TurnCancelled
                when entry.TurnId is not null => $"turn:{entry.TurnId}",
            EventKind.ToolRequested or EventKind.ToolResult or EventKind.OperationCompleted or EventKind.AgentActivity
                when entry.OperationId is not null => $"operation:{entry.OperationId}",
            EventKind.Marker => $"event:{entry.Id}",
            EventKind.ToolRequested or EventKind.OperationCompleted when entry.Communication is not null => $"event:{entry.Id}",
            _ => null
        };
        if (id is null)
            return null;

        var point = id.StartsWith("event:", StringComparison.Ordinal);
        var start = entry.StartedAt ?? (entry.Kind is EventKind.ToolRequested or EventKind.TurnStarted || point
            ? entry.ObservedAt : null);
        var end = entry.EndedAt ?? (entry.Kind is EventKind.ToolResult or EventKind.TurnCompleted or EventKind.TurnCancelled || point
            ? entry.ObservedAt : null);
        return new(agentId, id, entry.TurnId, entry.ActivityKind, entry.Label, entry.Status, start, end,
            entry.StartedAt.HasValue || point, entry.EndedAt.HasValue || point, point, entry.ExitCode);
    }

    public Activity Merge(Activity incoming)
    {
        var useStart = PreferBoundary(StartedAt, StartExact, incoming.StartedAt, incoming.StartExact, isStart: true);
        var useEnd = PreferBoundary(EndedAt, EndExact, incoming.EndedAt, incoming.EndExact, isStart: false);
        var incomingHasDetails = incoming.StartExact || incoming.EndExact;
        var currentHasDetails = StartExact || EndExact;
        return this with
        {
            TurnId = TurnId ?? incoming.TurnId,
            Kind = Kind == ActivityKind.Unknown || (incomingHasDetails && incoming.Kind != ActivityKind.Unknown)
                ? incoming.Kind : Kind,
            Label = (incomingHasDetails || !currentHasDetails ? incoming.Label : null) ?? Label ?? incoming.Label,
            Status = (incomingHasDetails || !currentHasDetails ? incoming.Status : null) ?? Status ?? incoming.Status,
            StartedAt = useStart ? incoming.StartedAt : StartedAt,
            EndedAt = useEnd ? incoming.EndedAt : EndedAt,
            StartExact = useStart ? incoming.StartExact : StartExact,
            EndExact = useEnd ? incoming.EndExact : EndExact,
            ExitCode = incoming.ExitCode ?? ExitCode
        };
    }

    private static bool PreferBoundary(long? current, bool currentExact, long? candidate, bool candidateExact,
        bool isStart)
    {
        if (candidate is null)
            return false;
        if (current is null)
            return true;
        if (currentExact != candidateExact)
            return candidateExact;
        return isStart ? candidate < current : candidate > current;
    }
}

