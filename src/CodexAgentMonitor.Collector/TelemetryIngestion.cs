using System.Threading.Channels;
using CodexAgentMonitor.Core;
using Microsoft.Extensions.Hosting;

namespace CodexAgentMonitor.Collector;

public sealed class TelemetryIngestion(ITelemetryIndex index) : BackgroundService
{
    private sealed record WriteRequest(TelemetryBatch Batch, TaskCompletionSource Saved);

    private readonly Channel<WriteRequest> writes = Channel.CreateBounded<WriteRequest>(
        new BoundedChannelOptions(16) { SingleReader = true });

    public async Task IngestAsync(ITelemetrySource source, CancellationToken cancellationToken)
    {
        await foreach (var batch in source.ReadAsync(cancellationToken))
        {
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await writes.Writer.WriteAsync(new WriteRequest(batch, saved), cancellationToken);
            // Once queued, acknowledge the write before advancing or disposing the source.
            await saved.Task;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var request in writes.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await index.CommitAsync(request.Batch, stoppingToken);
                    request.Saved.SetResult();
                }
                catch (Exception exception)
                {
                    request.Saved.SetException(exception);
                }
            }
        }
        finally
        {
            writes.Writer.TryComplete();
            while (writes.Reader.TryRead(out var request))
                request.Saved.TrySetCanceled(stoppingToken);
        }
    }
}

public sealed class CodexCollectionService(CodexLogSource source, TelemetryIngestion ingestion) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        ingestion.IngestAsync(source, stoppingToken);
}

