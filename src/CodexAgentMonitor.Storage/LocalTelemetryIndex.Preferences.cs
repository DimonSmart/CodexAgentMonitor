using System.Text.Json;
using CodexAgentMonitor.Core;
using Dapper;

namespace CodexAgentMonitor.Storage;

public sealed partial class LocalTelemetryIndex
{
    public async Task<GeneralPreferences> ReadGeneralPreferencesAsync(CancellationToken token = default) =>
        await ReadPreferenceAsync<GeneralPreferences>("workspace.general", token) ?? new();

    public Task SaveGeneralPreferencesAsync(GeneralPreferences preferences, CancellationToken token = default) =>
        WritePreferenceAsync("workspace.general", preferences, token);

    public Task<TelemetryPreferences?> ReadTelemetryPreferencesAsync(CancellationToken token = default) =>
        ReadPreferenceAsync<TelemetryPreferences>("telemetry", token);

    public Task SaveTelemetryPreferencesAsync(TelemetryPreferences preferences, CancellationToken token = default) =>
        WritePreferenceAsync("telemetry", preferences, token);

    public async Task<TimelinePreferences> ReadTimelinePreferencesAsync(CancellationToken token = default) =>
        await ReadPreferenceAsync<TimelinePreferences>("workspace.timeline", token) ?? new();

    public Task SaveTimelinePreferencesAsync(TimelinePreferences preferences, CancellationToken token = default)
    {
        if (!preferences.IsValid)
            throw new ArgumentOutOfRangeException(nameof(preferences));
        return WritePreferenceAsync("workspace.timeline", preferences, token);
    }

    public async Task<WarningThresholds> ReadWarningThresholdsAsync(CancellationToken token = default) =>
        await ReadPreferenceAsync<WarningThresholds>("workspace.warnings", token) ?? new();

    public Task SaveWarningThresholdsAsync(WarningThresholds thresholds, CancellationToken token = default)
    {
        if (!thresholds.IsValid)
            throw new ArgumentOutOfRangeException(nameof(thresholds));
        return WritePreferenceAsync("workspace.warnings", thresholds, token);
    }

    public async Task<PanelPreferences> ReadPanelPreferencesAsync(WorkspaceSide side, CancellationToken token = default) =>
        await ReadPreferenceAsync<PanelPreferences>(PanelKey(side), token) ??
        new(side == WorkspaceSide.Navigation ? 272 : 288);

    public Task SavePanelPreferencesAsync(WorkspaceSide side, PanelPreferences preferences,
        CancellationToken token = default) =>
        WritePreferenceAsync(PanelKey(side), preferences with
        {
            Width = Math.Clamp(preferences.Width, PanelPreferences.MinimumWidth, PanelPreferences.MaximumWidth)
        }, token);

    private static string PanelKey(WorkspaceSide side) => side switch
    {
        WorkspaceSide.Navigation => "workspace.navigation",
        WorkspaceSide.Inspector => "workspace.inspector",
        _ => throw new ArgumentOutOfRangeException(nameof(side), side, null)
    };

    private async Task<T?> ReadPreferenceAsync<T>(string key, CancellationToken token) where T : class
    {
        await using var db = await OpenAsync(DataOrigin.Codex, token);
        var json = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT Value FROM Settings WHERE Key = @key", new { key }, cancellationToken: token));
        return json is null ? null : JsonSerializer.Deserialize<T>(json);
    }

    private async Task WritePreferenceAsync<T>(string key, T preference, CancellationToken token)
    {
        var value = JsonSerializer.Serialize(preference);
        await writes.WaitAsync(token);
        try
        {
            await using var db = await OpenAsync(DataOrigin.Codex, token);
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO Settings(Key, Value) VALUES (@key, @value)
                ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value
                """, new { key, value }, cancellationToken: token));
        }
        finally
        {
            writes.Release();
        }
    }
}
