namespace CodexAgentMonitor.Storage;

public enum WorkspaceTheme { Dark, Light, System }
public enum SessionView { Timeline, Events, Statistics }
public enum ClockFormat { TwentyFourHour, TwelveHour }
public enum WorkspaceSide { Navigation, Inspector }

public sealed record GeneralPreferences(
    WorkspaceTheme Theme = WorkspaceTheme.Dark,
    bool LaunchBrowser = false,
    SessionView DefaultSessionView = SessionView.Timeline,
    ClockFormat TimeFormat = ClockFormat.TwentyFourHour);

public sealed record PanelPreferences(int Width, bool Expanded = true)
{
    public const int MinimumWidth = 160;
    public const int MaximumWidth = 560;
}
