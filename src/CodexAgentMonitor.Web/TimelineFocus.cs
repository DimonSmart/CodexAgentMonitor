using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Web;

public sealed record TimelineFocus(Activity Activity, long? At = null);
