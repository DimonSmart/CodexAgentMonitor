namespace CodexAgentMonitor.Storage;

public sealed record TelemetryPreferences(string[] AdditionalDirectories, int ReconciliationSeconds,
    bool ImportArchivedSessions)
{
    public const int MinimumReconciliationSeconds = 1;
    public const int MaximumReconciliationSeconds = 3600;
    public const int DefaultReconciliationSeconds = 5;
}
