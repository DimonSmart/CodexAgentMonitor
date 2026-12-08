namespace CodexAgentMonitor.Core;

public sealed record WarningThresholds(
    int ToolSeconds = 120, int WaitSeconds = 60, int SilenceSeconds = 120,
    int MatchingErrors = 3, int ToolCalls = 100, long TotalTokens = 1_000_000)
{
    public bool IsValid => ToolSeconds > 0 && WaitSeconds > 0 && SilenceSeconds > 0 &&
        MatchingErrors >= 2 && ToolCalls > 0 && TotalTokens > 0;
}

public enum WarningKind { LongToolCall, LongWait, EventGap, MatchingExitErrors, ManyToolCalls, HighTokens, ParallelFileChanges }

public sealed record ExecutionWarning(WarningKind Kind, string? Subject, long Value, bool Estimated = false,
    int? ExitCode = null, bool OpenOperation = false);

public sealed record ObservedEventTime(string AgentId, long ObservedAt)
{
    public ObservedEventTime() : this("", 0) { }
}

internal sealed record TimedWarning(WarningKind Kind, string? Subject, long Start, long Threshold, long? End, bool Estimated)
{
    public ExecutionWarning? Evaluate(long? now) =>
        (End ?? now) - Start is { } elapsed && elapsed >= Threshold
            ? new(Kind, Subject, elapsed, Estimated, OpenOperation: Kind is WarningKind.LongToolCall or WarningKind.LongWait)
            : null;
}

public sealed class WarningAssessment
{
    private readonly IReadOnlyList<ExecutionWarning> observed;
    private readonly IReadOnlyList<TimedWarning> pending;

    internal WarningAssessment(IReadOnlyList<ExecutionWarning> observed, IReadOnlyList<TimedWarning> pending)
    {
        this.observed = observed;
        this.pending = pending;
    }

    public bool HasOpenObservations => pending.Count > 0;

    public IReadOnlyList<ExecutionWarning> At(long? now = null) =>
        observed.Concat(pending.Select(item => item.Evaluate(now)).OfType<ExecutionWarning>())
            .GroupBy(item => (item.Kind, item.Subject, item.ExitCode))
            .Select(group => group.OrderByDescending(item => item.Value).ThenBy(item => item.Estimated).First())
            .OrderBy(item => item.Kind).ThenBy(item => item.Subject, StringComparer.Ordinal).ThenBy(item => item.ExitCode)
            .ToArray();
}

public sealed partial class StatisticsSnapshot
{
    public WarningAssessment AssessWarnings(WarningThresholds thresholds, ExecutionStatistics statistics,
        string? agentId = null, bool includeSubagents = true, bool useObservedClock = false)
    {
        var children = agents.Where(agent => agent.ParentId is not null).ToLookup(agent => agent.ParentId!);
        var scope = GetDepths(agents, children, agentId, includeSubagents);
        var people = agents.Where(item => scope.ContainsKey(item.Id)).ToDictionary(item => item.Id);
        var scopedActivities = activities.Where(item => scope.ContainsKey(item.AgentId)).ToArray();
        var byId = scopedActivities.ToDictionary(item => (item.AgentId, item.Id));
        var turns = scopedActivities.Where(item => item.Kind == ActivityKind.Turn).ToLookup(item => item.AgentId);
        var scopedCalls = calls.Where(item => scope.ContainsKey(item.AgentId)).ToArray();
        var completedCalls = scopedCalls.Where(item => item.CompletionObserved)
            .Select(item => (item.AgentId, item.OperationId)).ToHashSet();
        var sessionForAgent = FindSessionRoots(people, children);
        var eventsBySession = (eventTimes ?? []).Where(item => scope.ContainsKey(item.AgentId))
            .ToLookup(item => sessionForAgent[item.AgentId], item => item.ObservedAt);
        var observed = new List<ExecutionWarning>();
        var pending = new List<TimedWarning>();

        foreach (var group in scopedCalls.Where(item => !string.IsNullOrWhiteSpace(item.Name)).GroupBy(item => item.Name!))
        {
            if (group.Count() >= thresholds.ToolCalls)
                observed.Add(new(WarningKind.ManyToolCalls, group.Key, group.Count()));

            var exits = group.Select(call => byId.GetValueOrDefault((call.AgentId, call.OperationId)))
                .Where(item => item is { Status: "failed", ExitCode: not null and not 0 })
                .GroupBy(item => item!.ExitCode!.Value);
            foreach (var exit in exits.Where(exit => exit.Count() >= thresholds.MatchingErrors))
                observed.Add(new(WarningKind.MatchingExitErrors, group.Key, exit.Count(), ExitCode: exit.Key));
        }

        foreach (var call in scopedCalls)
        {
            if (byId.GetValueOrDefault((call.AgentId, call.OperationId)) is { Kind: not ActivityKind.WaitingForAgents } operation)
                AddDuration(WarningKind.LongToolCall, call.Name, operation, thresholds.ToolSeconds);
        }
        foreach (var wait in scopedActivities.Where(item => item.Kind == ActivityKind.WaitingForAgents))
            AddDuration(WarningKind.LongWait, people[wait.AgentId].Name ?? wait.AgentId, wait, thresholds.WaitSeconds);

        var silenceThreshold = thresholds.SilenceSeconds * 1000L;
        foreach (var session in people.Values.GroupBy(item => sessionForAgent[item.Id]))
        {
            var times = eventsBySession[session.Key].Distinct().Order().ToArray();
            if (times.Length == 0)
                continue;

            var execution = Merge(session.SelectMany(person => ObservedTurns(person, turns[person.Id], times[^1])));
            var gap = LongestEventGap(times, execution);
            var subject = people[session.Key].Name ?? session.Key;
            if (gap >= silenceThreshold)
                observed.Add(new(WarningKind.EventGap, subject, gap));
            if (!useObservedClock && session.Any(person => IsActive(person.Status)))
                pending.Add(new(WarningKind.EventGap, subject, times[^1], silenceThreshold, null, false));
        }

        if (statistics.Tokens.Total is { } total && total >= thresholds.TotalTokens)
            observed.Add(new(WarningKind.HighTokens, null, total));

        foreach (var path in ParallelChanges(byId))
            observed.Add(new(WarningKind.ParallelFileChanges, path, 0));

        return new(observed, pending);

        void AddDuration(WarningKind kind, string? subject, Activity operation, int seconds)
        {
            if (operation.IsPoint || operation.StartedAt is not { } start)
                return;
            var threshold = seconds * 1000L;
            if (operation.Confidence != Confidence.Unknown)
            {
                if (operation.EndedAt - start >= threshold)
                    observed.Add(new(kind, subject, operation.EndedAt!.Value - start,
                        operation.Confidence == Confidence.Estimated));
            }
            else if (operation.EndedAt is null && !completedCalls.Contains((operation.AgentId, operation.Id)) &&
                IsOpen(operation, people[operation.AgentId], turns[operation.AgentId]))
            {
                var end = useObservedClock
                    ? eventsBySession[sessionForAgent[operation.AgentId]].Max(value => (long?)value)
                    : null;
                var candidate = new TimedWarning(kind, subject, start, threshold, end, true);
                if (useObservedClock)
                {
                    if (candidate.Evaluate(null) is { } warning)
                        observed.Add(warning);
                }
                else
                    pending.Add(candidate);
            }
        }
    }

    private static bool IsActive(AgentStatus status) =>
        status is AgentStatus.Running or AgentStatus.Waiting or AgentStatus.AwaitingApproval;

    private static bool IsOpen(Activity operation, AgentSummary person, IEnumerable<Activity> turns) =>
        operation.Status is not ("completed" or "failed" or "declined" or "cancelled" or "interrupted") &&
        IsActive(person.Status) && !turns.Any(turn => operation.TurnId == turn.TurnId
            ? turn.EndedAt is not null
            : turn.StartedAt >= operation.StartedAt || turn.EndedAt >= operation.StartedAt);

    private static IEnumerable<Interval> ObservedTurns(AgentSummary person, IEnumerable<Activity> turns, long lastEvent)
    {
        var known = turns.Where(turn => turn.StartedAt is not null).OrderBy(turn => turn.StartedAt).ToArray();
        foreach (var turn in known)
        {
            var start = turn.StartedAt!.Value;
            var end = turn.EndedAt ?? (turn == known[^1] && IsActive(person.Status) ? lastEvent : start);
            if (start < end)
                yield return new(start, end);
        }
    }

    private static Dictionary<string, string> FindSessionRoots(IReadOnlyDictionary<string, AgentSummary> people,
        ILookup<string, AgentSummary> children)
    {
        var roots = new Dictionary<string, string>();
        foreach (var person in people.Values.Where(person => person.ParentId is null || !people.ContainsKey(person.ParentId))
            .Concat(people.Values))
        {
            var queue = new Queue<string>();
            queue.Enqueue(person.Id);
            while (queue.TryDequeue(out var id))
            {
                if (!roots.TryAdd(id, person.Id))
                    continue;
                foreach (var child in children[id].Where(child => people.ContainsKey(child.Id)))
                    queue.Enqueue(child.Id);
            }
        }
        return roots;
    }

    private static long LongestEventGap(long[] events, IReadOnlyList<Interval> execution)
    {
        long longest = 0;
        var index = 1;
        foreach (var interval in execution)
        {
            while (index < events.Length && events[index] <= interval.Start)
                index++;
            while (index < events.Length && events[index - 1] < interval.End)
            {
                var start = Math.Max(events[index - 1], interval.Start);
                var end = Math.Min(events[index], interval.End);
                longest = Math.Max(longest, end - start);
                if (events[index] >= interval.End)
                    break;
                index++;
            }
        }
        return longest;
    }

    private IEnumerable<string> ParallelChanges(IReadOnlyDictionary<(string, string), Activity> byId)
    {
        var confirmed = files.Where(item => item.Access.Kind is FileOperationKind.Write or FileOperationKind.Create or FileOperationKind.Delete &&
                IsAbsolute(item.Access.Path) && item.ActivityId is not null)
            .Select(item => (item.Access.Path, Activity: byId.GetValueOrDefault((item.AgentId, item.ActivityId!))))
            .Where(item => item.Activity is { Confidence: Confidence.Exact } activity && activity.StartedAt < activity.EndedAt);
        foreach (var path in confirmed.GroupBy(item => item.Path, StringComparer.Ordinal))
        {
            var intervals = path.GroupBy(item => item.Activity!.AgentId)
                .SelectMany(agent => Merge(agent.Select(item =>
                    new Interval(item.Activity!.StartedAt!.Value, item.Activity.EndedAt!.Value)))
                    .Select(interval => (Agent: agent.Key, Interval: interval)))
                .OrderBy(item => item.Interval.Start);
            long? latestEnd = null;
            string? latestAgent = null;
            foreach (var item in intervals)
            {
                if (latestEnd > item.Interval.Start && latestAgent != item.Agent)
                {
                    yield return path.Key;
                    break;
                }
                if (latestEnd is null || latestEnd < item.Interval.End)
                    (latestEnd, latestAgent) = (item.Interval.End, item.Agent);
            }
        }
    }
}
