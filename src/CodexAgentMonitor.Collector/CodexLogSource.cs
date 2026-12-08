using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CodexAgentMonitor.Core;
using Microsoft.Extensions.Logging;

namespace CodexAgentMonitor.Collector;

public sealed class CodexLogSource : ITelemetrySource
{
    private const string JournalPattern = "rollout-*.jsonl";
    private const string ArchiveDirectory = "archived_sessions";
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record JournalSettings(string[] Directories, TimeSpan ReconciliationInterval, bool ImportArchives);
    private sealed record FileHint(string Directory, string Path);

    private readonly CodexLogReader reader;
    private readonly ILogger<CodexLogSource> logger;
    private readonly SemaphoreSlim collection = new(1, 1);
    private readonly Channel<FileHint?> hints = Channel.CreateBounded<FileHint?>(new BoundedChannelOptions(512)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });
    private JournalSettings settings;

    public CodexLogSource(CodexLogReader reader, string codexHome, TimeSpan reconciliationInterval,
        ILogger<CodexLogSource> logger)
    {
        this.reader = reader;
        this.logger = logger;
        StandardDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(codexHome, "sessions")));
        settings = new([StandardDirectory], reconciliationInterval, false);
    }

    public string StandardDirectory { get; }

    public void Configure(IReadOnlyList<string> additionalDirectories, TimeSpan reconciliationInterval,
        bool importArchivedSessions)
    {
        var directories = importArchivedSessions ? additionalDirectories : additionalDirectories.Where(path => !IsArchive(path));
        directories = directories.Prepend(StandardDirectory);
        if (importArchivedSessions)
        {
            var archiveDirectories = directories
                .Where(directory => PathComparer.Equals(Path.GetFileName(directory), "sessions"))
                .Select(directory => Path.Combine(Path.GetDirectoryName(directory)!, ArchiveDirectory));
            directories = directories.Concat(archiveDirectories);
        }
        Volatile.Write(ref settings,
            new JournalSettings(directories.Distinct(PathComparer).ToArray(), reconciliationInterval, importArchivedSessions));
        hints.Writer.TryWrite(null);
    }

    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> operation, CancellationToken token)
    {
        await collection.WaitAsync(token);
        try
        {
            return await operation();
        }
        finally
        {
            collection.Release();
        }
    }

    public async IAsyncEnumerable<TelemetryBatch> ReplayAsync(string? sessionId,
        IReadOnlySet<string> indexedAgents, [EnumeratorCancellation] CancellationToken token)
    {
        var current = Volatile.Read(ref settings);
        var paths = current.Directories.SelectMany(directory => FindJournals(directory, current.ImportArchives))
            .Distinct(PathComparer).ToArray();
        HashSet<string>? related = null;
        if (sessionId is not null)
        {
            var identities = new Dictionary<string, AgentIdentity>(PathComparer);
            foreach (var path in paths)
            {
                try
                {
                    await foreach (var batch in reader.ReplayFileAsync(path, token))
                    {
                        if (batch.Agent is not { } agent)
                            continue;
                        identities.Add(path, agent);
                        break;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug("A Codex journal became unavailable during session discovery");
                }
            }

            related = new HashSet<string>(indexedAgents) { sessionId };
            foreach (var identity in identities.Values.Where(identity => identity.SessionId == sessionId))
                related.Add(identity.Id);
            int previousCount;
            do
            {
                previousCount = related.Count;
                foreach (var identity in identities.Values)
                    if (identity.SessionId is null && identity.ParentId is { } parent && related.Contains(parent))
                        related.Add(identity.Id);
            } while (related.Count != previousCount);
            paths = paths.Where(path => identities.TryGetValue(path, out var agent) && related.Contains(agent.Id)).ToArray();
        }

        foreach (var path in paths)
            await foreach (var batch in reader.ReplayFileAsync(path, token))
            {
                if (related is not null && batch.Agent is { } agent && !related.Contains(agent.Id))
                    break;
                yield return batch;
            }
    }

    public async IAsyncEnumerable<TelemetryBatch> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var watchers = new Dictionary<string, FileSystemWatcher>(PathComparer);

        try
        {
            do
            {
                var current = Volatile.Read(ref settings);
                foreach (var (directory, watcher) in watchers.ToArray())
                {
                    if (current.Directories.Contains(directory, PathComparer) && Directory.Exists(directory))
                        continue;
                    watcher.Dispose();
                    watchers.Remove(directory);
                }

                var scanned = new HashSet<string>(PathComparer);
                foreach (var directory in current.Directories)
                {
                    if (!IsCurrent(current))
                        break;

                    if (!Directory.Exists(directory))
                        continue;

                    if (!watchers.ContainsKey(directory) && WatchDirectory(directory) is { } watcher)
                        watchers.Add(directory, watcher);

                    foreach (var path in FindJournals(directory, current.ImportArchives))
                    {
                        if (!IsCurrent(current))
                            break;
                        if (scanned.Add(path))
                            await foreach (var batch in ReadFileAsync(path, current, cancellationToken))
                                yield return batch;
                    }
                }

                var lastScan = Stopwatch.GetTimestamp();
                while (IsCurrent(current) &&
                    await WaitForHintAsync(hints.Reader, current.ReconciliationInterval - Stopwatch.GetElapsedTime(lastScan),
                        cancellationToken))
                {
                    var changed = new HashSet<string>(PathComparer);
                    for (var count = 0; count < 256 && hints.Reader.TryRead(out var hint); count++)
                    {
                        if (hint is not null && watchers.ContainsKey(hint.Directory) &&
                            (current.ImportArchives || !IsArchive(Path.GetRelativePath(hint.Directory, hint.Path))) &&
                            IsWithinJournalDirectory(hint))
                            changed.Add(hint.Path);
                    }

                    foreach (var path in changed)
                        await foreach (var batch in ReadFileAsync(path, current, cancellationToken))
                            yield return batch;
                }
            } while (!cancellationToken.IsCancellationRequested);
        }
        finally
        {
            foreach (var watcher in watchers.Values)
                watcher.Dispose();
        }
    }

    private FileSystemWatcher? WatchDirectory(string directory)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory, JournalPattern)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += (_, args) => hints.Writer.TryWrite(new FileHint(directory, args.FullPath));
            watcher.Changed += (_, args) => hints.Writer.TryWrite(new FileHint(directory, args.FullPath));
            watcher.Renamed += (_, args) => hints.Writer.TryWrite(new FileHint(directory, args.FullPath));
            watcher.Error += (_, _) => logger.LogDebug("File notifications interrupted; periodic reconciliation remains active");
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            watcher?.Dispose();
            logger.LogDebug("A configured Codex directory could not be watched");
            return null;
        }
    }

    private bool IsCurrent(JournalSettings current) => ReferenceEquals(current, Volatile.Read(ref settings));

    private async IAsyncEnumerable<TelemetryBatch> ReadFileAsync(string path, JournalSettings current,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The ingestion service acknowledges each commit before the source advances.
        await collection.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrent(current))
                yield break;

            await using var batches = reader.ReadFileAsync(path, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                try
                {
                    if (!await batches.MoveNextAsync())
                        yield break;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug("A Codex journal became unavailable during reading");
                    yield break;
                }

                yield return batches.Current;
            }
        }
        finally
        {
            collection.Release();
        }
    }

    private static IEnumerable<string> FindJournals(string directory, bool importArchives)
    {
        try
        {
            var files = Directory.GetFiles(directory, JournalPattern, new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            });
            return importArchives ? files : files.Where(path => !IsArchive(Path.GetRelativePath(directory, path)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsArchive(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(ArchiveDirectory, PathComparer);

    private static bool IsWithinJournalDirectory(FileHint hint)
    {
        try
        {
            // Match reconciliation's policy of avoiding links below a configured directory.
            for (var path = hint.Path; path is not null; path = Path.GetDirectoryName(path))
            {
                if (PathComparer.Equals(path, hint.Directory))
                    return true;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A notification can outlive the file.
        }
        return false;
    }

    private static async Task<bool> WaitForHintAsync(ChannelReader<FileHint?> reader, TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        if (remaining <= TimeSpan.Zero)
            return false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(remaining);
        try
        {
            return await reader.WaitToReadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}

