namespace CodexAgentMonitor.Storage;

public enum TimelineDensity { Compact, Normal, Comfortable }
public enum TimelineScale { FitSession, LastMinute, LastFiveMinutes }

public sealed record TimelinePreferences(
    TimelineDensity Density = TimelineDensity.Normal,
    TimelineScale DefaultScale = TimelineScale.FitSession,
    bool FollowLive = true,
    bool ShowInteractions = false,
    bool ShowCompletedAgents = true,
    string ModelColor = "#8e7acd",
    string ToolColor = "#5783c6",
    string FileColor = "#459c95",
    string TestColor = "#65a66b",
    string WaitingColor = "#bc9c59",
    string ResponseColor = "#ba7b9b",
    string CompactionColor = "#c28b56",
    string IdleColor = "#8895a4",
    string UnknownColor = "#8895a4")
{
    public bool IsValid => Enum.IsDefined(Density) && Enum.IsDefined(DefaultScale) &&
        new[] { ModelColor, ToolColor, FileColor, TestColor, WaitingColor, ResponseColor, CompactionColor, IdleColor, UnknownColor }
            .All(color => color is { Length: 7 } && color[0] == '#' && color.Skip(1).All(Uri.IsHexDigit));
}
