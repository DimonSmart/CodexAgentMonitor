using CodexAgentMonitor.Storage;
using Microsoft.Data.Sqlite;

namespace CodexAgentMonitor.Tests;

public sealed class WorkspacePreferencesTests
{
    [Fact]
    public async Task WorkspacePreferencesSurviveReopeningAndSimulationReset()
    {
        var directory = Directory.CreateTempSubdirectory("codex-workspace-");
        try
        {
            LocalTelemetryIndex OpenIndex() => new(Path.Combine(directory.FullName, "codex.sqlite"),
                Path.Combine(directory.FullName, "simulation.sqlite"));

            var index = OpenIndex();
            await index.InitializeAsync();
            Assert.Equal(new GeneralPreferences(), await index.ReadGeneralPreferencesAsync());
            Assert.Equal(new PanelPreferences(272), await index.ReadPanelPreferencesAsync(WorkspaceSide.Navigation));
            Assert.Equal(new PanelPreferences(288), await index.ReadPanelPreferencesAsync(WorkspaceSide.Inspector));

            var general = new GeneralPreferences(WorkspaceTheme.System, true, SessionView.Statistics, ClockFormat.TwelveHour);
            var timeline = new TimelinePreferences(TimelineDensity.Compact, TimelineScale.LastMinute, false, true, false, ToolColor: "#123456");
            var navigation = new PanelPreferences(344, false);
            var inspector = new PanelPreferences(382);
            await index.SaveGeneralPreferencesAsync(general);
            await index.SaveTimelinePreferencesAsync(timeline);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => index.SaveTimelinePreferencesAsync(timeline with { ToolColor = "red" }));
            await index.SavePanelPreferencesAsync(WorkspaceSide.Navigation, navigation);
            await index.SavePanelPreferencesAsync(WorkspaceSide.Inspector, inspector);
            await index.ClearSimulationAsync();
            await index.DeleteCodexHistoryAsync();

            var reopened = OpenIndex();
            await reopened.InitializeAsync();
            Assert.Equal(general, await reopened.ReadGeneralPreferencesAsync());
            Assert.Equal(timeline, await reopened.ReadTimelinePreferencesAsync());
            Assert.Equal(navigation, await reopened.ReadPanelPreferencesAsync(WorkspaceSide.Navigation));
            Assert.Equal(inspector, await reopened.ReadPanelPreferencesAsync(WorkspaceSide.Inspector));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
