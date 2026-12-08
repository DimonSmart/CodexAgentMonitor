namespace CodexAgentMonitor.Storage;

public sealed record DiagnosticsPreferences(string LogLevel = "Information", bool ParserDiagnostics = false)
{
    public bool IsValid => LogLevel is "Verbose" or "Debug" or "Information" or "Warning" or "Error" or "Fatal";
}
