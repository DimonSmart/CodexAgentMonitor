using System.Text.Json;

namespace CodexAgentMonitor.Collector;

public sealed record CodexToolPayload(string? Tool = null, string? Server = null, string? Arguments = null,
    string? Result = null, string? Command = null, string? Output = null, string? Error = null)
{
    public static CodexToolPayload? Parse(string json) => CodexJsonlParser.ParseToolPayload(json);
}

internal static partial class CodexJsonlParser
{
    internal static CodexToolPayload? ParseToolPayload(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var payload = root.Field("payload");
        return (root.String("type"), payload.String("type")) switch
        {
            ("response_item", "function_call") => new(Tool: payload.String("name"),
                Arguments: Content(payload.Field("arguments")), Command: RequestedCommand(payload)),
            ("response_item", "custom_tool_call") => new(Tool: payload.String("name"),
                Arguments: Content(payload.Field("input"))),
            ("response_item", "function_call_output" or "custom_tool_call_output") =>
                new(Result: Content(payload.Field("output"))),
            ("event_msg", "item_completed") => CompletedToolPayload(payload.Field("item")),
            _ => null
        };
    }

    private static CodexToolPayload? CompletedToolPayload(JsonElement item) => item.String("type") switch
    {
        "CommandExecution" => new(Command: Content(item.Field("command")), Output: item.String("aggregated_output"),
            Error: ErrorMessage(item.Field("error"))),
        "McpToolCall" => new(Tool: item.String("tool"), Server: item.String("server"),
            Arguments: Content(item.Field("arguments")), Result: Content(item.Field("result")),
            Error: ErrorMessage(item.Field("error")) ?? McpErrorMessage(item.Field("result"))),
        "CollabAgentToolCall" => new(Tool: item.String("tool")),
        "FileChange" => new(Result: item.String("stdout"),
            Error: item.String("status") == "failed" ? item.String("stderr") : null),
        _ => null
    };

    private static string? RequestedCommand(JsonElement payload)
    {
        if (payload.String("name") is not ("exec_command" or "shell_command"))
            return null;

        var arguments = payload.Field("arguments");
        if (arguments.ValueKind != JsonValueKind.String)
            return arguments.String("cmd") ?? arguments.String("command");
        try
        {
            using var document = JsonDocument.Parse(arguments.GetString()!);
            return document.RootElement.String("cmd") ?? document.RootElement.String("command");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Content(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText()
    };

    private static string? ErrorMessage(JsonElement error) => error.ValueKind == JsonValueKind.String
        ? error.GetString() : error.String("message");

    private static string? McpErrorMessage(JsonElement result)
    {
        if (result.Field("isError").ValueKind != JsonValueKind.True ||
            result.Field("content") is not { ValueKind: JsonValueKind.Array } content)
            return null;
        var messages = content.EnumerateArray().Where(item => item.String("type") == "text")
            .Select(item => item.String("text")).OfType<string>().ToArray();
        return messages.Length == 0 ? null : string.Join('\n', messages);
    }
}
