namespace CodexAgentMonitor.Web;

internal static class StatisticsText
{
    public static string Number(long? value) => value?.ToString("N0") ?? "N/A";

    public static string Duration(double? milliseconds, bool estimated = false) => milliseconds is { } time
        ? $"{(estimated ? "≈ " : "")}{time / 1000:0.###} s" : "N/A";

    public static string Mean(double? value, bool estimated = false) => Format(value, "0.##", estimated);
    public static string Ratio(double? value, bool estimated = false) => Format(value, "P0", estimated);

    private static string Format(double? value, string format, bool estimated) => value is { } known
        ? (estimated ? "≈ " : "") + known.ToString(format) : "N/A";
}
