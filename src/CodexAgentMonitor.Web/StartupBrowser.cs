using System.ComponentModel;
using System.Diagnostics;

namespace CodexAgentMonitor.Web;

internal static class StartupBrowser
{
    internal static void Open(IEnumerable<string> addresses, ILogger logger)
    {
        var address = addresses.Select(value => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null)
            .FirstOrDefault(uri => uri is { IsLoopback: true, Scheme: "http" or "https" });
        if (address is null)
            return;

        try
        {
            using var process = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            logger.LogWarning("Unable to open the startup browser ({ErrorType}).", exception.GetType().Name);
        }
    }
}
