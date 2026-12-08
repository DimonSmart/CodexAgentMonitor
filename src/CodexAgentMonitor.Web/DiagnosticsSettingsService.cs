using CodexAgentMonitor.Storage;
using Serilog.Core;
using Serilog.Events;

namespace CodexAgentMonitor.Web;

public sealed class DiagnosticsSettingsService(LocalTelemetryIndex index, LoggingLevelSwitch general, LoggingLevelSwitch parser)
{
    public Task<DiagnosticsPreferences> ReadAsync() => index.ReadDiagnosticsPreferencesAsync();

    public async Task InitializeAsync() => Apply(await ReadAsync());

    public async Task SaveAsync(DiagnosticsPreferences preferences)
    {
        await index.SaveDiagnosticsPreferencesAsync(preferences);
        Apply(preferences);
    }

    private void Apply(DiagnosticsPreferences preferences)
    {
        if (!preferences.IsValid) preferences = new();
        general.MinimumLevel = Enum.Parse<LogEventLevel>(preferences.LogLevel);
        parser.MinimumLevel = preferences.ParserDiagnostics ? LogEventLevel.Debug :
            (general.MinimumLevel < LogEventLevel.Information ? LogEventLevel.Information : general.MinimumLevel);
    }
}
