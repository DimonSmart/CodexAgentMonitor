using CodexAgentMonitor.Core;
using Dapper;
using System.Security.Cryptography;
using System.Text;

namespace CodexAgentMonitor.Storage;

public sealed record IndexDiagnostics(long Sources, long Events, long UnknownEvents);
public sealed record UnknownEventGroup(string Fingerprint, long Count);

public sealed partial class LocalTelemetryIndex
{
    public async Task<DiagnosticsPreferences> ReadDiagnosticsPreferencesAsync(CancellationToken token = default) =>
        await ReadPreferenceAsync<DiagnosticsPreferences>("diagnostics", token) ?? new();

    public Task SaveDiagnosticsPreferencesAsync(DiagnosticsPreferences preferences, CancellationToken token = default)
    {
        if (!preferences.IsValid) throw new ArgumentOutOfRangeException(nameof(preferences));
        return WritePreferenceAsync("diagnostics", preferences, token);
    }

    public async Task<IReadOnlyList<UnknownEventGroup>> ReadUnknownEventGroupsAsync(CancellationToken token = default)
    {
        await using var db = await OpenAsync(DataOrigin.Codex, token);
        var groups = await db.QueryAsync<(string SourceType, long Count)>(new CommandDefinition(
            "SELECT SourceType, count(*) AS Count FROM Events WHERE Kind = @unknown GROUP BY SourceType ORDER BY Count DESC LIMIT 100",
            new { unknown = EventKind.Unknown }, cancellationToken: token));
        return groups.Select(group => new UnknownEventGroup(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(group.SourceType)))[..12], group.Count)).ToArray();
    }

    public async Task<IndexDiagnostics> ReadIndexDiagnosticsAsync(CancellationToken token = default)
    {
        await using var db = await OpenAsync(DataOrigin.Codex, token);
        return await db.QuerySingleAsync<IndexDiagnostics>(new CommandDefinition("""
            SELECT (SELECT count(*) FROM SourcePositions) AS Sources,
                   count(*) AS Events, count(CASE WHEN Kind = @unknown THEN 1 END) AS UnknownEvents
            FROM Events
            """, new { unknown = EventKind.Unknown }, cancellationToken: token));
    }
}
