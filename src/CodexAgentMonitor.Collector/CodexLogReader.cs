using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using CodexAgentMonitor.Core;
using Microsoft.Extensions.Logging;

namespace CodexAgentMonitor.Collector;

public sealed class CodexLogReader(ITelemetryIndex index, ILogger<CodexLogReader> logger)
{
    private const int BufferSize = 64 * 1024;
    private const int BatchSize = 256;
    private const int InlineLineSize = 256 * 1024;
    private const int FingerprintWindow = 512;

    public IAsyncEnumerable<TelemetryBatch> ReadFileAsync(string path, CancellationToken cancellationToken) =>
        ReadFileAsync(path, resume: true, cancellationToken);

    internal IAsyncEnumerable<TelemetryBatch> ReplayFileAsync(string path, CancellationToken cancellationToken) =>
        ReadFileAsync(path, resume: false, cancellationToken);

    private async IAsyncEnumerable<TelemetryBatch> ReadFileAsync(string path, bool resume,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.Asynchronous);
        var createdAt = File.GetCreationTimeUtc(stream.SafeFileHandle);
        var writtenAt = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        var length = stream.Length;
        var checkpoint = resume ? await index.ReadCheckpointAsync(path, cancellationToken) : null;
        if (checkpoint is not null && (checkpoint.RecordChain is null || checkpoint.Offset > length ||
            checkpoint.FileCreatedAt != createdAt ||
            (length <= checkpoint.ObservedLength && checkpoint.FileWrittenAt != writtenAt) ||
            checkpoint.Fingerprint != await FingerprintAsync(stream, checkpoint.Offset, cancellationToken)))
        {
            checkpoint = null;
        }

        var cursor = checkpoint?.Offset ?? 0;
        var lineOffset = cursor;
        var agent = checkpoint?.Agent;
        var ownTurnStarted = checkpoint?.OwnTurnStarted ?? false;
        var currentTurn = checkpoint?.CurrentTurnId;
        var storage = new byte[BufferSize];
        using var line = new MemoryStream();
        using var recordHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // The chain identifies the records through this newline and is stable across renames and replays.
        var chain = new byte[SHA256.HashSizeInBytes];
        if (checkpoint?.RecordChain is { } savedChain)
            Convert.FromHexString(savedChain).CopyTo(chain, 0);
        var chainInput = new byte[2 * SHA256.HashSizeInBytes];
        var largeRecord = false;
        byte lastByte = 0;
        var completed = 0;
        var committedThrough = cursor;
        var events = new List<SourceEvent>(BatchSize);

        while (cursor < length)
        {
            stream.Position = cursor;
            var count = await stream.ReadAsync(storage.AsMemory(0, (int)Math.Min(BufferSize, length - cursor)),
                cancellationToken);
            if (count == 0)
                break;

            for (var start = 0; start < count;)
            {
                var newline = Array.IndexOf(storage, (byte)'\n', start, count - start);
                var segment = (newline < 0 ? count : newline) - start;
                recordHash.AppendData(storage.AsSpan(start, segment));
                if (segment > 0)
                    lastByte = storage[start + segment - 1];
                largeRecord |= line.Length + segment > InlineLineSize;
                if (!largeRecord)
                    line.Write(storage, start, segment);

                var consumed = segment + (newline < 0 ? 0 : 1);
                start += consumed;
                cursor += consumed;
                if (newline < 0)
                    break;

                chain.CopyTo(chainInput, 0);
                recordHash.GetHashAndReset(chainInput.AsSpan(SHA256.HashSizeInBytes));
                SHA256.HashData(chainInput, chain);

                var byteLength = cursor - lineOffset - 1 - (lastByte == (byte)'\r' ? 1 : 0);
                if (byteLength > 0)
                {
                    try
                    {
                        var bytes = line.GetBuffer().AsMemory(0, (int)line.Length);
                        var bomLength = bytes.Span.StartsWith("\uFEFF"u8) ? 3 : 0;
                        var occurrence = Convert.ToHexString(chain);
                        var entry = largeRecord
                            ? LargeJsonlRecord.Parse(stream, lineOffset + bomLength, byteLength - bomLength, occurrence,
                                cancellationToken)
                            : ParseInline(bytes.Slice(bomLength, (int)byteLength - bomLength), occurrence);
                        if (entry.Agent is { } discovered)
                        {
                            if (agent?.Id != discovered.Id)
                            {
                                currentTurn = null;
                                ownTurnStarted = false;
                            }
                            agent = discovered;
                        }

                        var belongsToAgent = agent is not null &&
                            (entry.ReportedAgentId is null || entry.ReportedAgentId == agent.Id);
                        if (belongsToAgent && entry.Kind == EventKind.TurnStarted && entry.TurnId is not null)
                        {
                            currentTurn = entry.TurnId;
                            ownTurnStarted = true;
                        }

                        if (entry.Kind == EventKind.Unknown)
                            logger.LogDebug("Encountered an unclassified Codex event; type is retained in the local index");

                        if (belongsToAgent && (agent!.ParentId is null || ownTurnStarted ||
                            entry.Agent is not null || entry.ReportedAgentId == agent.Id ||
                            IsAddressedAgentMessage(entry, agent)))
                        {
                            events.Add(new SourceEvent(entry with { TurnId = entry.TurnId ?? currentTurn },
                                lineOffset, byteLength));
                        }

                        if (belongsToAgent && (entry.Kind is EventKind.TurnCompleted or EventKind.TurnCancelled) &&
                            entry.TurnId is not null && entry.TurnId == currentTurn)
                            currentTurn = null;
                    }
                    catch (JsonException)
                    {
                        logger.LogDebug("Skipped an invalid record in a Codex JSONL source");
                    }
                }

                line.SetLength(0);
                largeRecord = false;
                lastByte = 0;
                lineOffset = cursor;
                completed++;
                if (completed == BatchSize)
                {
                    yield return await FinishBatchAsync();
                    events = new List<SourceEvent>(BatchSize);
                    committedThrough = lineOffset;
                    completed = 0;
                }
            }
        }

        if (lineOffset > committedThrough)
            yield return await FinishBatchAsync();

        async Task<TelemetryBatch> FinishBatchAsync()
        {
            var fingerprint = await FingerprintAsync(stream, lineOffset, cancellationToken);
            var position = new SourceCheckpoint(lineOffset, fingerprint, agent, currentTurn, ownTurnStarted,
                Convert.ToHexString(chain), createdAt, writtenAt, length);
            return new TelemetryBatch(DataOrigin.Codex, path, agent, events, position);
        }
    }

    private static TelemetryEvent ParseInline(ReadOnlyMemory<byte> record, string occurrence) =>
        CodexJsonlParser.Parse(record, $"{occurrence}:{Convert.ToHexString(SHA256.HashData(record.Span))}");

    private static bool IsAddressedAgentMessage(TelemetryEvent entry, AgentIdentity agent) =>
        entry is { Kind: EventKind.Marker, Communication.Kind: CommunicationKind.Message } &&
        entry.Communication.Recipients.Any(recipient => recipient == agent.Id || recipient == agent.Path);

    private static async Task<string> FingerprintAsync(FileStream stream, long offset, CancellationToken token)
    {
        var size = (int)Math.Min(offset, FingerprintWindow);
        var sample = new byte[size * 2];
        stream.Position = 0;
        await stream.ReadExactlyAsync(sample.AsMemory(0, size), token);
        stream.Position = offset - size;
        await stream.ReadExactlyAsync(sample.AsMemory(size, size), token);
        return Convert.ToHexString(SHA256.HashData(sample));
    }
}

