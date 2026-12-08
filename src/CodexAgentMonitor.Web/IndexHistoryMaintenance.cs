using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;

namespace CodexAgentMonitor.Web;

public sealed class IndexHistoryMaintenance(LocalTelemetryIndex index, CodexLogSource source,
    IHostApplicationLifetime lifetime)
{
    public Task<IndexRebuildResult> RebuildAsync(string? sessionId) =>
        RunAsync(token => index.RebuildCodexAsync(sessionId,
            agents => source.ReplayAsync(sessionId, agents, token), DateTimeOffset.UtcNow, token));

    public Task<int> DeleteAsync() => RunAsync(index.DeleteCodexHistoryAsync);

    public Task<int> SetRetentionAsync(int? days) =>
        RunAsync(token => index.SetHistoryRetentionAsync(days, DateTimeOffset.UtcNow, token));

    private Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation)
    {
        var token = lifetime.ApplicationStopping;
        return Task.Run(() => source.RunExclusiveAsync(() => operation(token), token), token);
    }
}

public sealed class IndexRetentionService(LocalTelemetryIndex index, CodexLogSource source,
    ILogger<IndexRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                if (await index.ReadHistoryRetentionAsync(stoppingToken) is not null)
                    await source.RunExclusiveAsync(
                        () => index.PruneHistoryAsync(DateTimeOffset.UtcNow, stoppingToken), stoppingToken);
            }
            catch (SqliteException)
            {
                logger.LogWarning("Codex history retention could not run and will retry");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
