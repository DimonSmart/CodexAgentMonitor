using System.Globalization;
using CodexAgentMonitor.Storage;

namespace CodexAgentMonitor.Web;

internal sealed class WorkspaceClock(ClockFormat format)
{
    internal string Format(long? time, bool date = true, bool precise = true)
    {
        if (time is not { } value)
            return "N/A";

        var pattern = (date ? "yyyy-MM-dd " : "") +
            (format == ClockFormat.TwelveHour ? "hh:mm" : "HH:mm") +
            (precise ? ":ss.fff" : "") +
            (format == ClockFormat.TwelveHour ? " tt" : "");
        return DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString(pattern, CultureInfo.InvariantCulture);
    }
}
