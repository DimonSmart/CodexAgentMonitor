using CodexAgentMonitor.Storage;
using CodexAgentMonitor.Web;
using Serilog.Core;
using Serilog.Events;

namespace CodexAgentMonitor.Tests;

public sealed class DiagnosticsSettingsTests
{
    [Fact]
    public async Task SettingsPersistAndControlLevelsAfterRestart()
    {
        var directory = Directory.CreateTempSubdirectory("diagnostics-");
        try
        {
            var index = new LocalTelemetryIndex(Path.Combine(directory.FullName, "codex.db"), Path.Combine(directory.FullName, "simulation.db"));
            await index.InitializeAsync();
            Assert.Equal(new IndexDiagnostics(0, 0, 0), await index.ReadIndexDiagnosticsAsync());
            Assert.Empty(await index.ReadUnknownEventGroupsAsync());
            var general = new LoggingLevelSwitch();
            var parser = new LoggingLevelSwitch();
            var service = new DiagnosticsSettingsService(index, general, parser);
            await service.SaveAsync(new("Warning", true));
            Assert.Equal(LogEventLevel.Warning, general.MinimumLevel);
            Assert.Equal(LogEventLevel.Debug, parser.MinimumLevel);
            var restarted = new DiagnosticsSettingsService(index, general = new(), parser = new());
            await restarted.InitializeAsync();
            Assert.Equal(new DiagnosticsPreferences("Warning", true), await restarted.ReadAsync());
            Assert.Equal(LogEventLevel.Warning, general.MinimumLevel);
            Assert.Equal(LogEventLevel.Debug, parser.MinimumLevel);
            await restarted.SaveAsync(new("Error", false));
            Assert.Equal(LogEventLevel.Error, parser.MinimumLevel);
            await restarted.SaveAsync(new("Debug", false));
            Assert.Equal(LogEventLevel.Information, parser.MinimumLevel);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => restarted.SaveAsync(new("invalid", false)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(true);
        }
    }
}
