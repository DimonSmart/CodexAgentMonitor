namespace CodexAgentMonitor.Core;

public enum ExecutionOutcome { Unknown, Completed, Failed, Cancelled }

public sealed record ExecutionEvidence(string AgentId, string EventId);

public sealed record ExecutionPhase(long StartedAt, long? EndedAt, AgentStatus State,
    Confidence StartConfidence, Confidence EndConfidence);

public sealed record AgentExecutionSpan(string Id, string AgentId, string? TurnId,
    long? StartedAt, long? EndedAt, long? ConfirmedThrough,
    Confidence StartConfidence, Confidence EndConfidence, AgentStatus State, ExecutionOutcome Outcome)
{
    public string? ParentExecutionId { get; init; }
    public string? RootTurnId { get; init; }
    public string? TaskId { get; init; }
    public string? Label { get; init; }
    public ExecutionEvidence? Assignment { get; init; }
    public IReadOnlyList<ExecutionEvidence> Evidence { get; init; } = [];
    public IReadOnlyList<ExecutionPhase> Phases { get; init; } = [];
    public long? ObservedEnd => EndedAt ?? ConfirmedThrough ?? StartedAt;
    public bool IsOpen => EndedAt is null;
    public bool IsActive => IsOpen && State is AgentStatus.Running or AgentStatus.Waiting or AgentStatus.AwaitingApproval;

    public bool Intersects(long from, long to) =>
        (StartedAt ?? EndedAt) is { } start && ObservedEnd is { } end && start <= to && end >= from;
}

public sealed record ExecutionSignal(string AgentId, string EventId, EventKind Kind, string? TurnId,
    long? At, string? RelatedAgentId, string? Status, string? OperationId, AgentCommunication? Communication)
{
    public ExecutionEvidence Evidence => new(AgentId, EventId);
}

/// <summary>Rebuildable projection of execution evidence, independent of UI and persistence.</summary>
public static class AgentExecutionReconstruction
{
    public static IReadOnlyList<AgentExecutionSpan> Build(IReadOnlyList<AgentSummary> agents,
        IEnumerable<Activity> boundaries, IEnumerable<ExecutionSignal> signals)
    {
        var events = signals.DistinctBy(e => (e.AgentId, e.EventId))
            .OrderBy(e => e.At is null).ThenBy(e => e.At).ThenBy(e => e.EventId, StringComparer.Ordinal).ToArray();
        var activities = boundaries.GroupBy(a => (a.AgentId, a.Id))
            .Select(g => g.Aggregate((a, b) => a.Merge(b))).ToLookup(a => a.AgentId);
        var spans = new List<AgentExecutionSpan>();
        var byId = agents.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var byAgent = events.ToLookup(e => e.AgentId);
        var identities = agents.SelectMany(a => new[] { (Key: a.Id, Id: a.Id), (Key: a.Path, Id: a.Id) })
            .Where(x => x.Key is not null).ToLookup(x => x.Key!, x => x.Id, StringComparer.Ordinal);
        string? Resolve(string? value)
        {
            if (value is null) return null;
            var matches = identities[value].Distinct(StringComparer.Ordinal).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        var lifecycle = events.Where(e => e.At.HasValue && e.Communication?.Kind is
                CommunicationKind.AgentStarted or CommunicationKind.AgentTaskCompleted or CommunicationKind.Interrupt)
            .Select(e => (Event: e, Target: Resolve(e.RelatedAgentId) ??
                (e.Communication!.Recipients.Count == 1 ? Resolve(e.Communication.Recipients[0]) : null)))
            .Where(x => x.Target is not null).ToLookup(x => x.Target!);

        foreach (var agent in agents)
        {
            var own = byAgent[agent.Id].ToArray();
            var ownSpans = activities[agent.Id].Where(a => a.Kind == ActivityKind.Turn)
                .Select(a =>
                {
                    var proof = own.Where(e => e.TurnId == a.TurnId && e.Kind is
                        EventKind.TurnStarted or EventKind.TurnCompleted or EventKind.TurnCancelled).ToArray();
                    var ended = a.EndedAt;
                    var outcome = ended.HasValue ? Outcome(a.Status) : ExecutionOutcome.Unknown;
                    if (proof.Any(e => e.Kind == EventKind.TurnCancelled)) outcome = ExecutionOutcome.Cancelled;
                    else if (proof.Any(e => e.Kind == EventKind.TurnCompleted && e.Status == "failed")) outcome = ExecutionOutcome.Failed;
                    else if (ended.HasValue && outcome == ExecutionOutcome.Unknown && proof.Any(e => e.Kind == EventKind.TurnCompleted))
                        outcome = ExecutionOutcome.Completed;
                    var confirmed = own.Where(e => a.TurnId is not null && e.TurnId == a.TurnId && e.At.HasValue &&
                        (!a.StartedAt.HasValue || e.At >= a.StartedAt) && (!ended.HasValue || e.At <= ended))
                        .Select(e => e.At).Append(a.StartedAt).Max();
                    return new AgentExecutionSpan($"{agent.Id}/{a.Id}", agent.Id, a.TurnId,
                        a.StartedAt, ended, ended ?? confirmed,
                        Boundary(a.StartedAt, a.StartExact), Boundary(ended, a.EndExact),
                        EndState(outcome), outcome) { Evidence = proof.Select(e => e.Evidence).ToArray(), Label = a.Label };
                }).ToList();

            // Explicit lifecycle observations can fill gaps where a child journal is absent.
            AgentExecutionSpan? pending = null;
            foreach (var (entry, _) in lifecycle[agent.Id])
            {
                var at = entry.At!.Value;
                var kind = entry.Communication!.Kind;
                if (kind == CommunicationKind.AgentStarted)
                {
                    if (pending is not null) continue; // repeated start is not a new task
                    pending = new($"{agent.Id}/event:{entry.AgentId}:{entry.EventId}", agent.Id, null,
                        at, null, at, Confidence.Estimated, Confidence.Unknown, AgentStatus.Unknown, ExecutionOutcome.Unknown)
                        { Evidence = [entry.Evidence] };
                    continue;
                }
                // An interrupt notification is not necessarily a completed cancellation.
                if (kind == CommunicationKind.Interrupt) continue;
                if (pending is { } open)
                {
                    var result = Outcome(entry.Status);
                    pending = null;
                    AddFallback(open with { EndedAt = at, ConfirmedThrough = at, EndConfidence = Confidence.Estimated,
                        State = EndState(result), Outcome = result, Evidence = [.. open.Evidence, entry.Evidence] });
                }
                else
                {
                    if (ownSpans.Any(s => s.EndedAt == at || s.Intersects(at, at))) continue;
                    AddFallback(new($"{agent.Id}/event:{entry.AgentId}:{entry.EventId}", agent.Id, null,
                        null, at, at, Confidence.Unknown, Confidence.Estimated, AgentStatus.Unknown, Outcome(entry.Status))
                        { Evidence = [entry.Evidence] });
                }
            }
            if (pending is not null) AddFallback(pending);

            void AddFallback(AgentExecutionSpan fallback)
            {
                var start = fallback.StartedAt ?? fallback.EndedAt;
                var end = fallback.EndedAt ?? fallback.StartedAt;
                var candidates = ownSpans.Where(s => s.TurnId is not null && start.HasValue && end.HasValue &&
                    (s.Intersects(start.Value, end.Value) ||
                     (fallback.EndedAt is null && s.StartedAt >= start && s.EndedAt is null))).ToArray();
                if (candidates.Length == 0) { ownSpans.Add(fallback); return; }
                if (candidates.Length != 1) return; // never guess between multiple turns
                var current = candidates[0];
                var mergedStart = current.StartedAt ?? fallback.StartedAt;
                var mergedEnd = current.EndedAt ?? fallback.EndedAt;
                if (mergedStart > mergedEnd) return;
                var outcome = current.Outcome == ExecutionOutcome.Unknown ? fallback.Outcome : current.Outcome;
                ownSpans[ownSpans.IndexOf(current)] = current with
                {
                    StartedAt = mergedStart, EndedAt = mergedEnd,
                    ConfirmedThrough = mergedEnd ?? current.ConfirmedThrough,
                    StartConfidence = current.StartedAt.HasValue ? current.StartConfidence : fallback.StartConfidence,
                    EndConfidence = current.EndedAt.HasValue ? current.EndConfidence : fallback.EndConfidence,
                    Outcome = outcome, State = EndState(outcome),
                    Evidence = current.Evidence.Concat(fallback.Evidence).Distinct().ToArray()
                };
            }

            // Unidentified turn boundaries remain distinct evidence; do not infer a turn ID.
            AgentExecutionSpan? unidentified = null;
            foreach (var e in own.Where(e => e.TurnId is null && e.At.HasValue && e.Kind is
                EventKind.TurnStarted or EventKind.TurnCompleted or EventKind.TurnCancelled))
            {
                if (e.Kind == EventKind.TurnStarted)
                {
                    if (unidentified is null)
                        unidentified = new($"{agent.Id}/event:{e.EventId}", agent.Id, null, e.At, null, e.At,
                            Confidence.Estimated, Confidence.Unknown, AgentStatus.Unknown, ExecutionOutcome.Unknown)
                            { Evidence = [e.Evidence] };
                }
                else
                {
                    var outcome = e.Kind == EventKind.TurnCancelled ? ExecutionOutcome.Cancelled :
                        e.Status == "failed" ? ExecutionOutcome.Failed : ExecutionOutcome.Completed;
                    var span = unidentified ?? new($"{agent.Id}/event:{e.EventId}", agent.Id, null, null, null, null,
                        Confidence.Unknown, Confidence.Unknown, AgentStatus.Unknown, ExecutionOutcome.Unknown);
                    AddFallback(span with { EndedAt = e.At, ConfirmedThrough = e.At, EndConfidence = Confidence.Estimated,
                        State = EndState(outcome), Outcome = outcome, Evidence = [.. span.Evidence, e.Evidence] });
                    unidentified = null;
                }
            }
            if (unidentified is not null) AddFallback(unidentified);

            var ordered = ownSpans.OrderBy(s => s.StartedAt ?? s.EndedAt).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
            for (var i = 0; i < ordered.Length; i++)
            {
                var span = ordered[i];
                var isLast = i == ordered.Length - 1;
                // Current agent status only describes the latest episode, never historical episodes.
                if (span.IsOpen && isLast && agent.Status is AgentStatus.Running or AgentStatus.Waiting or AgentStatus.AwaitingApproval)
                    span = span with { State = agent.Status, ConfirmedThrough = Max(span.ConfirmedThrough, agent.LastObservedAt) };
                var phases = activities[agent.Id].Where(a => a.Kind == ActivityKind.WaitingForAgents &&
                    a.StartedAt.HasValue && span.StartedAt.HasValue && a.StartedAt >= span.StartedAt &&
                    (span.EndedAt is null || a.StartedAt <= span.EndedAt) &&
                    (span.TurnId is not null ? a.TurnId == span.TurnId :
                        a.EndedAt.HasValue && span.EndedAt.HasValue && a.EndedAt <= span.EndedAt))
                    .Select(a => new ExecutionPhase(a.StartedAt!.Value,
                        a.EndedAt.HasValue && span.EndedAt.HasValue ? Math.Min(a.EndedAt.Value, span.EndedAt.Value) : a.EndedAt,
                        AgentStatus.Waiting, Boundary(a.StartedAt, a.StartExact), Boundary(a.EndedAt, a.EndExact))).ToArray();
                spans.Add(span with { Phases = phases });
            }
        }

        // Assignment and parent-turn attribution require explicit participant and turn evidence.
        var assignments = events.Where(e => e.Communication?.Kind is CommunicationKind.Spawn or CommunicationKind.TaskAssignment)
            .GroupBy(e => (e.AgentId, Key: e.OperationId ?? e.EventId))
            .SelectMany(g =>
            {
                var anchor = g.FirstOrDefault(e => e.Kind != EventKind.ToolResult && e.At.HasValue);
                if (anchor is null) return Enumerable.Empty<(ExecutionSignal Signal, string Target)>();
                return g.SelectMany(e => e.Communication!.Recipients.Append(e.RelatedAgentId))
                    .Select(Resolve).OfType<string>().Distinct().Select(id => (Signal: anchor, Target: id));
            }).ToLookup(x => x.Target);
        var linked = new Dictionary<string, AgentExecutionSpan>(StringComparer.Ordinal);
        foreach (var group in spans.GroupBy(s => s.AgentId))
        {
            AgentExecutionSpan? previous = null;
            foreach (var original in group.OrderBy(s => s.StartedAt ?? s.EndedAt).ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                var span = original;
                var candidate = assignments[group.Key].Where(x => x.Signal.At.HasValue && span.StartedAt.HasValue &&
                    x.Signal.At <= span.StartedAt && (previous is null || previous.EndedAt.HasValue &&
                    x.Signal.At >= previous.EndedAt)).OrderByDescending(x => x.Signal.At).ToArray();
                if (candidate.Length > 0 && (candidate.Length == 1 || candidate[0].Signal.At != candidate[1].Signal.At))
                {
                    var assignment = candidate[0].Signal;
                    var parent = spans.Where(s => s.AgentId == assignment.AgentId &&
                        assignment.TurnId is not null && s.TurnId == assignment.TurnId &&
                        byId[group.Key].ParentId == s.AgentId).Take(2).ToArray();
                    span = span with { Assignment = assignment.Evidence, TaskId = assignment.OperationId ?? assignment.EventId,
                        Label = assignment.Communication?.Message ?? span.Label,
                        ParentExecutionId = parent.Length == 1 ? parent[0].Id : null,
                        Evidence = [.. span.Evidence, assignment.Evidence] };
                }
                linked.Add(span.Id, span);
                previous = span;
            }
        }
        return linked.Values.Select(span =>
        {
            var cursor = span;
            var visited = new HashSet<string>();
            while (visited.Add(cursor.Id))
            {
                if (byId[cursor.AgentId].ParentId is null) return span with { RootTurnId = cursor.TurnId };
                if (cursor.ParentExecutionId is not { } parent || !linked.TryGetValue(parent, out var next)) break;
                cursor = next;
            }
            return span;
        }).OrderBy(s => s.StartedAt ?? s.EndedAt).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
    }

    private static long? Max(long? first, long? second) => first is { } a && second is { } b ? Math.Max(a, b) : first ?? second;

    private static Confidence Boundary(long? at, bool exact) =>
        at is null ? Confidence.Unknown : exact ? Confidence.Exact : Confidence.Estimated;
    private static ExecutionOutcome Outcome(string? status) => status?.ToLowerInvariant() switch
    {
        "completed" or "success" or "succeeded" => ExecutionOutcome.Completed,
        "failed" or "error" => ExecutionOutcome.Failed,
        "cancelled" or "canceled" or "aborted" => ExecutionOutcome.Cancelled,
        _ => ExecutionOutcome.Unknown
    };
    private static AgentStatus EndState(ExecutionOutcome outcome) => outcome switch
    {
        ExecutionOutcome.Completed => AgentStatus.Completed,
        ExecutionOutcome.Failed => AgentStatus.Failed,
        ExecutionOutcome.Cancelled => AgentStatus.Cancelled,
        _ => AgentStatus.Unknown
    };
}
