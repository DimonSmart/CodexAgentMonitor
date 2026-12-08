using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Storage;

namespace CodexAgentMonitor.Web;

internal static class ToolCallDetails
{
    public static CodexToolPayload Format(IReadOnlyList<ActivityOriginal> originals, CancellationToken token)
    {
        CodexToolPayload? request = null;
        CodexToolPayload? result = null;
        CodexToolPayload? completed = null;
        foreach (var original in originals)
        {
            token.ThrowIfCancellationRequested();
            if (original.Json is null || CodexToolPayload.Parse(original.Json) is not { } payload)
                continue;

            switch (original.SourceType)
            {
                case "response_item/function_call":
                case "response_item/custom_tool_call":
                    request ??= payload;
                    break;
                case "response_item/function_call_output":
                case "response_item/custom_tool_call_output":
                    result = payload;
                    break;
                default:
                    completed = payload;
                    break;
            }
        }

        return new(
            Tool: Redact(request?.Tool ?? completed?.Tool),
            Server: Redact(completed?.Server),
            Arguments: Redact(request?.Arguments ?? completed?.Arguments),
            Result: Redact(completed?.Result ?? result?.Result),
            Command: Redact(completed?.Command ?? request?.Command),
            Output: Redact(completed?.Output),
            Error: Redact(completed?.Error));
    }

    private static string? Redact(string? value) => value is null ? null : EventRedaction.TextOrJson(value);
}
