using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Storage;

namespace CodexAgentMonitor.Web;

public sealed class TelemetrySettingsService(LocalTelemetryIndex index, CodexLogSource source,
    TelemetryPreferences defaults)
{
    public string StandardDirectory => source.StandardDirectory;

    public async Task<TelemetryPreferences> ReadAsync(CancellationToken token = default) =>
        await index.ReadTelemetryPreferencesAsync(token) ?? defaults;

    public async Task InitializeAsync()
    {
        var preferences = await ReadAsync();
        Apply(preferences);
    }

    public Task<TelemetryPreferences> SaveAsync(TelemetryPreferences preferences, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(preferences.ReconciliationSeconds,
            TelemetryPreferences.MinimumReconciliationSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(preferences.ReconciliationSeconds,
            TelemetryPreferences.MaximumReconciliationSeconds);
        var updated = preferences with { AdditionalDirectories = NormalizeDirectories(preferences.AdditionalDirectories) };
        return source.RunExclusiveAsync(async () =>
        {
            await index.SaveTelemetryPreferencesAsync(updated, token);
            Apply(updated);
            return updated;
        }, token);
    }

    internal static string[] NormalizeDirectories(IEnumerable<string> directories) =>
        directories.Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Select(directory =>
            {
                var path = directory.Trim();
                if (!Path.IsPathFullyQualified(path))
                    throw new ArgumentException("Enter absolute paths for the additional directories.");
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            })
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();

    private void Apply(TelemetryPreferences preferences) =>
        source.Configure(preferences.AdditionalDirectories, TimeSpan.FromSeconds(preferences.ReconciliationSeconds),
            preferences.ImportArchivedSessions);
}
