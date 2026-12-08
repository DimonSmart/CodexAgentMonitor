namespace CodexAgentMonitor.Core;

public sealed record TokenUsage(long? Input, long? CachedInput, long? Output, long? Reasoning, long? Total)
{
    public static TokenUsage Sum(IEnumerable<TokenUsage> entries)
    {
        var readings = entries.ToArray();
        return new(SumField(readings.Select(item => item.Input)), SumField(readings.Select(item => item.CachedInput)),
            SumField(readings.Select(item => item.Output)), SumField(readings.Select(item => item.Reasoning)),
            SumField(readings.Select(item => item.Total)));
    }

    private static long? SumField(IEnumerable<long?> values)
    {
        var sum = values.OfType<long>().Aggregate((decimal?)null, (total, value) => (total ?? 0) + value);
        return sum <= long.MaxValue ? (long?)sum : null;
    }
}

public sealed record TokenReading(string AgentId, string? ResponseId, long? ObservedAt, bool Cumulative, TokenUsage Usage);
public sealed record ObservedToolCall(string AgentId, string OperationId, string? Name, bool CompletionObserved = false)
{
    public ObservedToolCall() : this("", "", null) { }
}
public sealed record ToolStatistics(string? Name, int Calls, int Errors, long? Duration, bool Estimated, int? RepeatedExitErrors);
public sealed record AgentTokenStatistics(string AgentId, string Name, long Total);
public sealed record TimeStatistics(long? Active, long? Waiting, long? Unknown, long? Tool, long? Model,
    bool ActiveEstimated, bool WaitingEstimated, bool UnknownEstimated, bool ToolEstimated, bool ModelEstimated);

public sealed record ExecutionStatistics(
    int Agents, int? Depth, long? ObservedSpan, TimeStatistics Time, int? PeakConcurrency, double? MeanConcurrency,
    double? MeanOperation, long? LongestOperation, bool OperationEstimated, long? LongestGap,
    int Errors, int? FilesRead, int? FilesWritten,
    IReadOnlyList<ToolStatistics> Tools, TokenUsage Tokens, int? ModelRequests, IReadOnlyList<AgentTokenStatistics> AgentTokens)
{
    public int ToolCalls => Tools.Sum(tool => tool.Calls);
    public int UniqueTools => Tools.Count(tool => tool.Name is not null);
    public double? WaitingFraction => Time.Active + Time.Waiting is > 0 and var total
        ? (double)Time.Waiting!.Value / total : null;
}

public sealed partial class StatisticsSnapshot(
    IReadOnlyList<AgentSummary> agents,
    IReadOnlyList<Activity> activities,
    IReadOnlyList<ObservedToolCall> calls,
    IReadOnlyList<TokenReading> tokens,
    IReadOnlyList<ObservedFileOperation> files,
    IReadOnlyList<ObservedEventTime>? eventTimes = null)
{
    public (long? Milliseconds, Confidence Confidence) CurrentTurnDuration(string sessionId, long? now)
    {
        var root = agents.FirstOrDefault(agent => agent.SessionId == sessionId && agent.ParentId is null);
        if (root is null)
            return (null, Confidence.Unknown);
        var turn = activities.Where(item => item.AgentId == root.Id && item.Kind == ActivityKind.Turn)
            .OrderByDescending(item => item.StartedAt ?? item.EndedAt ?? long.MinValue)
            .ThenByDescending(item => item.EndedAt ?? long.MinValue).FirstOrDefault();
        if (turn?.StartedAt is not { } start)
            return (null, Confidence.Unknown);
        if (turn.EndedAt is { } end)
            return end < start ? (null, Confidence.Unknown) :
                (end - start, turn.Confidence);
        if (root.Status is not (AgentStatus.Running or AgentStatus.Waiting or AgentStatus.AwaitingApproval) ||
            now is null || now < start)
            return (null, Confidence.Unknown);
        return (now - start, Confidence.Estimated);
    }

    public IReadOnlyList<FileOperationSummary> AgentFiles(string agentId)
    {
        var agent = agents.FirstOrDefault(item => item.Id == agentId);
        if (agent is null)
            return [];

        var byActivity = activities.ToDictionary(item => (item.AgentId, item.Id));
        var operations = files
            .GroupBy(item => (item.AgentId, Id: item.ActivityId ?? item.EventId, item.Access.Path, item.Access.Kind))
            .Select(group => group.OrderByDescending(item => item.Access.HasChanges)
                .ThenByDescending(item => item.ObservedAt).First())
            .Select(item => (Operation: item, Activity: item.ActivityId is { } id
                ? byActivity.GetValueOrDefault((item.AgentId, id)) : null))
            .ToArray();
        var others = operations.Where(item => item.Operation.AgentId != agentId &&
                item.Activity is { Confidence: Confidence.Exact } && IsAbsolute(item.Operation.Access.Path))
            .ToLookup(item => item.Operation.Access.Path, StringComparer.Ordinal);

        return operations.Where(item => item.Operation.AgentId == agentId &&
                item.Operation.Access.Kind != FileOperationKind.UnknownModification)
            .GroupBy(item => (item.Operation.Access.Path, item.Operation.Access.Kind))
            .Select(group =>
            {
                var matching = others[group.Key.Path];
                var conflict = group.Any(item => item.Activity is { Confidence: Confidence.Exact } own &&
                    matching.Any(other => (group.Key.Kind != FileOperationKind.Read ||
                            other.Operation.Access.Kind != FileOperationKind.Read) &&
                        own.StartedAt < own.EndedAt && other.Activity!.StartedAt < other.Activity.EndedAt &&
                        own.StartedAt < other.Activity.EndedAt && other.Activity.StartedAt < own.EndedAt));
                var latest = group.Select(item => item.Activity is { EndExact: true, EndedAt: { } end }
                        ? (Time: (long?)end, Estimated: false)
                        : (Time: item.Operation.ObservedAt, Estimated: item.Operation.ObservedAt.HasValue))
                    .OrderByDescending(item => item.Time).ThenBy(item => item.Estimated).First();
                return new FileOperationSummary(group.Key.Path, group.Key.Kind, group.Count(), latest.Time,
                    latest.Estimated, conflict, group.Select(item => item.Operation).Where(item => item.Access.HasChanges)
                        .OrderByDescending(item => item.ObservedAt).ToArray());
            })
            .OrderByDescending(item => item.LastInteractionAt).ThenBy(item => item.Path, StringComparer.Ordinal)
            .ThenBy(item => item.Kind).ToArray();
    }

    private static bool IsAbsolute(string path) => Path.IsPathFullyQualified(path) || path.StartsWith('/');

    public IReadOnlyList<ToolCallGroup> AgentTools(string agentId)
    {
        var byId = activities.Where(item => item.AgentId == agentId).ToDictionary(item => item.Id);
        return calls.Where(call => call.AgentId == agentId)
            .Select(call => (call.Name, Activity: byId.GetValueOrDefault(call.OperationId)))
            .GroupBy(item => ToolIdentity.FromName(item.Name))
            .Select(group => new ToolCallGroup(group.Key, group.Select(item => item.Activity).OfType<Activity>().ToArray(), group.Count()))
            .ToArray();
    }

    public ExecutionStatistics Calculate(string? agentId = null, bool includeSubagents = true)
    {
        var children = agents.Where(agent => agent.ParentId is not null).ToLookup(agent => agent.ParentId!);
        var depths = GetDepths(agents, children, agentId, includeSubagents);
        var people = agents.Where(agent => depths.ContainsKey(agent.Id)).ToArray();
        var observedStart = people.Select(agent => agent.StartedAt).Min();
        var observedEnd = people.Select(agent => agent.LastObservedAt).Max();
        var span = observedEnd - observedStart;
        var byAgent = activities.Where(activity => depths.ContainsKey(activity.AgentId)).ToLookup(activity => activity.AgentId);
        var selectedCalls = calls.Where(call => depths.ContainsKey(call.AgentId)).ToArray();
        var toolOperations = selectedCalls.ToLookup(call => call.AgentId, call => call.OperationId);
        var active = new List<Interval>();
        var waiting = new List<Interval>();
        var unknown = new List<Interval>();
        var tool = new List<Interval>();
        var model = new List<Interval>();
        var observed = new List<Interval>();
        var operations = new List<Interval>();
        var activeEstimated = false;
        var waitingEstimated = false;
        var unknownEstimated = false;
        var toolEstimated = false;
        var modelEstimated = false;
        var operationEstimated = false;
        foreach (var person in people)
        {
            var intervals = byAgent[person.Id].Where(item => !item.IsPoint && item.Confidence != Confidence.Unknown)
                .Select(item => (Activity: item, Interval: new Interval(item.StartedAt!.Value, item.EndedAt!.Value)))
                .ToArray();
            var estimates = intervals.Where(item => item.Activity.Confidence == Confidence.Estimated)
                .Select(item => item.Activity).ToArray();
            activeEstimated |= estimates.Length > 0 || intervals.Any(item => item.Activity.Kind == ActivityKind.Turn);
            waitingEstimated |= estimates.Any(item => item.Kind == ActivityKind.WaitingForAgents);
            unknownEstimated |= estimates.Any(item => item.Kind is ActivityKind.Unknown or ActivityKind.WaitingForAgents);
            modelEstimated |= estimates.Any(item => item.Kind == ActivityKind.ModelInference);
            operationEstimated |= estimates.Any(item => item.Kind != ActivityKind.Turn);
            observed.AddRange(intervals.Where(item => item.Activity.Kind != ActivityKind.Turn).Select(item => item.Interval));
            observed.AddRange(byAgent[person.Id].Where(item => item.IsPoint || item.Kind == ActivityKind.Turn ||
                    item.Confidence == Confidence.Unknown)
                .SelectMany(item => ObservedPoints(item.StartedAt, item.EndedAt)));
            observed.AddRange(ObservedPoints(person.StartedAt, person.LastObservedAt));
            operations.AddRange(intervals.Where(item => item.Activity.Kind != ActivityKind.Turn).Select(item => item.Interval));
            var waits = Merge(intervals.Where(item => item.Activity.Kind == ActivityKind.WaitingForAgents).Select(item => item.Interval));
            var unknowns = Subtract(Merge(intervals.Where(item => item.Activity.Kind == ActivityKind.Unknown)
                .Select(item => item.Interval)), waits);
            var working = Merge(intervals.Where(item => item.Activity.Kind is not (ActivityKind.WaitingForAgents or ActivityKind.Unknown))
                .Select(item => item.Interval));
            var observedWork = Subtract(working, Merge(waits.Concat(unknowns))).ToArray();
            active.AddRange(observedWork.Length == 0 && working.Count > 0
                ? [new Interval(working[0].Start, working[0].Start)] : observedWork);
            waiting.AddRange(waits);
            unknown.AddRange(unknowns);
            var ids = toolOperations[person.Id].ToHashSet();
            toolEstimated |= estimates.Any(item => ids.Contains(item.Id));
            tool.AddRange(Merge(intervals.Where(item => ids.Contains(item.Activity.Id)).Select(item => item.Interval)));
            model.AddRange(Merge(intervals.Where(item => item.Activity.Kind == ActivityKind.ModelInference).Select(item => item.Interval)));
        }

        var tokenGroups = tokens.Where(token => depths.ContainsKey(token.AgentId)).ToLookup(token => token.AgentId);
        var usage = people.Select(person => (Person: person, Usage: CountTokens(person, tokenGroups[person.Id]))).ToArray();
        var requestCounts = tokenGroups.Select(group => group.Where(reading => reading.ResponseId is not null)
            .Select(reading => reading.ResponseId).Distinct().Count()).ToArray();
        var filesInScope = files.Where(item => depths.ContainsKey(item.AgentId)).Select(item => item.Access).ToArray();
        var occupied = Merge(observed);
        var gaps = occupied.Skip(1).Zip(occupied, (next, previous) => next.Start - previous.End).ToArray();
        var activityById = people.SelectMany(person => byAgent[person.Id]).ToDictionary(item => (item.AgentId, item.Id));
        var tools = selectedCalls.GroupBy(call => call.Name).Select(group => SummarizeTool(group, activityById))
            .OrderByDescending(item => item.Duration).ThenByDescending(item => item.Calls).ThenBy(item => item.Name).ToArray();
        var waitingTime = Length(waiting);
        var activeTime = Length(active);
        var peak = Peak(active);
        return new(people.Length, people.Length == 0 ? null : depths.Values.Max(), span,
            new(activeTime, waitingTime, Length(unknown), Length(tool), Length(model),
                activeEstimated, waitingEstimated, unknownEstimated, toolEstimated, modelEstimated),
            peak, span > 0 && activeTime is not null ? (double)activeTime.Value / span.Value : null,
            operations.Count == 0 ? null : operations.Average(item => item.Length),
            operations.Count == 0 ? null : operations.Max(item => item.Length),
            operationEstimated, span is null or 0 ? null : gaps.DefaultIfEmpty(0).Max(),
            activityById.Values.Count(item => item.Status == "failed"),
            FileCount(filesInScope, false), FileCount(filesInScope, true), tools,
            TokenUsage.Sum(usage.Select(item => item.Usage)), requestCounts.Any(count => count > 0) ? requestCounts.Sum() : null,
            usage.Where(item => item.Usage.Total.HasValue)
                .Select(item => new AgentTokenStatistics(item.Person.Id, item.Person.Name ?? item.Person.Id, item.Usage.Total!.Value))
                .OrderByDescending(item => item.Total).ThenBy(item => item.AgentId).ToArray());
    }

    private static Dictionary<string, int> GetDepths(IReadOnlyList<AgentSummary> people,
        ILookup<string, AgentSummary> children, string? selected, bool descendants)
    {
        var ids = people.Select(person => person.Id).ToHashSet();
        var roots = selected is not null ? people.Where(person => person.Id == selected) :
            people.Where(person => person.ParentId is null || !ids.Contains(person.ParentId));
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        AddTree(roots);
        if (selected is null)
            AddTree(people);
        return depths;

        void AddTree(IEnumerable<AgentSummary> starts)
        {
            var queue = new Queue<(AgentSummary Agent, int Depth)>(starts.Select(person => (person, 0)));
            while (queue.TryDequeue(out var item))
            {
                if (!depths.TryAdd(item.Agent.Id, item.Depth) || !descendants)
                    continue;
                foreach (var child in children[item.Agent.Id])
                    queue.Enqueue((child, item.Depth + 1));
            }
        }
    }

    private static TokenUsage CountTokens(AgentSummary person, IEnumerable<TokenReading> entries)
    {
        var readings = entries.OrderByDescending(item => item.ObservedAt).ToArray();
        var responses = readings.Where(item => !item.Cumulative && item.ResponseId is not null)
            .GroupBy(item => item.ResponseId).Select(group => Latest(group.Select(item => item.Usage))).ToArray();
        // A child snapshot can include inherited counters. Only independently attributed responses are counted for children.
        var snapshots = person.ParentId is null
            ? readings.Where(item => item.Cumulative).ToArray()
            : [];
        var detailed = TokenUsage.Sum(responses);
        var cumulative = Latest(snapshots.Select(item => item.Usage));
        // These are two views of the same counters. Use the best observed lower bound per field.
        return new(Max(cumulative.Input, detailed.Input), Max(cumulative.CachedInput, detailed.CachedInput),
            Max(cumulative.Output, detailed.Output), Max(cumulative.Reasoning, detailed.Reasoning),
            Max(cumulative.Total, detailed.Total));

        static long? Max(long? first, long? second) => first is { } a && second is { } b ? Math.Max(a, b) : first ?? second;
    }

    private static TokenUsage Latest(IEnumerable<TokenUsage> usage)
    {
        var readings = usage.ToArray();
        return new(First(item => item.Input), First(item => item.CachedInput), First(item => item.Output),
            First(item => item.Reasoning), First(item => item.Total));

        long? First(Func<TokenUsage, long?> read) => readings.Select(read).FirstOrDefault(value => value.HasValue);
    }

    private static int? FileCount(IEnumerable<ObservedFileAccess> accesses, bool write)
    {
        var paths = accesses.Where(item => (item.Kind != FileOperationKind.Read) == write)
            .Select(item => item.Path).Distinct().Count();
        return paths == 0 ? null : paths;
    }

    private static ToolStatistics SummarizeTool(IGrouping<string?, ObservedToolCall> calls,
        IReadOnlyDictionary<(string, string), Activity> activities)
    {
        var operations = calls.Select(call => activities.GetValueOrDefault((call.AgentId, call.OperationId)))
            .OfType<Activity>().ToArray();
        var times = operations.Where(item => item.Confidence != Confidence.Unknown).ToArray();
        var failures = operations.Where(item => item.Status == "failed").ToArray();
        var knownExits = failures.Where(item => item.ExitCode.HasValue).ToArray();
        return new(calls.Key, calls.Count(), failures.Length, times.Length == 0 ? null : times.Sum(item => item.EndedAt - item.StartedAt),
            times.Any(item => item.Confidence == Confidence.Estimated),
            calls.Key is null || failures.Length > 0 && knownExits.Length == 0 ? null :
                knownExits.GroupBy(item => item.ExitCode).Where(group => group.Count() > 1).Sum(group => group.Count()));
    }

    private static int? Peak(IReadOnlyList<Interval> intervals)
    {
        if (intervals.Count == 0)
            return null;
        var count = 0;
        var peak = 0;
        var boundaries = intervals.Where(item => item.Length > 0)
            .SelectMany(item => new[] { (At: item.Start, Delta: 1), (At: item.End, Delta: -1) });
        foreach (var point in boundaries.GroupBy(item => item.At).OrderBy(group => group.Key))
        {
            count += point.Sum(item => item.Delta);
            peak = Math.Max(peak, count);
        }
        return peak;
    }

    private static long? Length(List<Interval> intervals) =>
        intervals.Count == 0 ? null : intervals.Sum(item => item.Length);

    private static IEnumerable<Interval> ObservedPoints(long? start, long? end)
    {
        if (start is { } first)
            yield return new(first, first);
        if (end is { } last && last != start)
            yield return new(last, last);
    }

    private static List<Interval> Merge(IEnumerable<Interval> source)
    {
        var merged = new List<Interval>();
        foreach (var interval in source.OrderBy(item => item.Start).ThenBy(item => item.End))
        {
            if (merged.Count == 0 || merged[^1].End < interval.Start)
                merged.Add(interval);
            else if (merged[^1].End < interval.End)
                merged[^1] = merged[^1] with { End = interval.End };
        }
        return merged;
    }

    private static IEnumerable<Interval> Subtract(IReadOnlyList<Interval> intervals, IReadOnlyList<Interval> excluded)
    {
        var first = 0;
        foreach (var interval in intervals)
        {
            if (interval.Length == 0)
            {
                yield return interval;
                continue;
            }
            while (first < excluded.Count && excluded[first].End <= interval.Start)
                first++;
            var start = interval.Start;
            for (var index = first; index < excluded.Count && excluded[index].Start < interval.End; index++)
            {
                var cut = excluded[index];
                if (cut.Start > start)
                    yield return new(start, cut.Start);
                start = Math.Max(start, cut.End);
            }
            if (start < interval.End)
                yield return new(start, interval.End);
        }
    }

    private readonly record struct Interval(long Start, long End)
    {
        public long Length => End - Start;
    }
}

public sealed record ToolIdentity(string? Server, string? Name)
{
    public static ToolIdentity FromName(string? name)
    {
        if (name is not null && name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var separator = name.IndexOf("__", 5, StringComparison.Ordinal);
            if (separator > 5 && separator + 2 < name.Length)
                return new(name[5..separator], name[(separator + 2)..]);
        }
        return new(null, name);
    }
}

public sealed record ToolCallGroup(ToolIdentity Identity, IReadOnlyList<Activity> Activities, int Calls)
{
    public int Errors => Activities.Count(item => item.Status == "failed");
    public long? Duration => Activities.Count == Calls && Activities.All(item => item.Confidence != Confidence.Unknown)
        ? Activities.Sum(item => item.EndedAt!.Value - item.StartedAt!.Value) : null;
    public double? MeanDuration => Duration is { } duration && Calls > 0 ? (double)duration / Calls : null;
    public bool Estimated => Activities.Any(item => item.Confidence == Confidence.Estimated);
}
