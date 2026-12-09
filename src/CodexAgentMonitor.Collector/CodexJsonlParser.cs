using System.Globalization;
using System.Text.Json;
using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Collector;

internal static partial class CodexJsonlParser
{
    internal static TelemetryEvent Parse(ReadOnlyMemory<byte> line, string id)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var payload = root.Field("payload");
        var type = root.String("type");
        var inner = payload.String("type");
        var observed = DateTimeOffset.TryParse(root.String("timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) ? (long?)time.ToUnixTimeMilliseconds() : null;
        var entry = new TelemetryEvent(id, inner is null ? type ?? "unknown" : $"{type}/{inner}", EventKind.Unknown, observed)
        {
            TurnId = payload.String("turn_id"),
            ReportedAgentId = payload.String("thread_id")
        };

        return type switch
        {
            "session_meta" => ParseMetadata(entry, payload),
            "turn_context" => entry with
            {
                Kind = EventKind.TurnContext,
                Model = payload.String("model"),
                Effort = payload.String("effort")
            },
            "event_msg" => ParseEvent(entry, payload, inner),
            "response_item" => ParseResponseItem(entry, payload, inner),
            "inter_agent_communication" => CommunicationMarker(entry, ReadAgentMessage(payload)),
            "token_usage_record" => TokenEntry(entry, payload.Field("usage"),
                payload.String("response_id")),
            "compacted" => Marker(entry, ActivityKind.ContextCompaction, "Context compaction"),
            _ => entry
        };
    }

    private static TelemetryEvent ParseMetadata(TelemetryEvent entry, JsonElement payload)
    {
        var id = payload.String("id");
        if (string.IsNullOrEmpty(id))
            return entry;

        var spawn = payload.Field("source").Field("subagent").Field("thread_spawn");
        var parent = payload.String("parent_thread_id") ?? spawn.String("parent_thread_id");
        return entry with
        {
            Kind = EventKind.AgentDiscovered,
            Agent = new AgentIdentity(id, payload.String("session_id") ?? (parent is null ? id : null), parent,
                payload.String("agent_nickname") ?? spawn.String("agent_nickname"), spawn.String("agent_role"),
                payload.String("agent_path") ?? spawn.String("agent_path"), payload.String("cwd"),
                payload.String("originator") ?? payload.String("source"), payload.String("cli_version"))
            {
                TaskName = NonEmpty(payload.String("task_name")) ?? NonEmpty(spawn.String("task_name"))
            }
        };
    }

    private static TelemetryEvent ParseEvent(TelemetryEvent entry, JsonElement payload, string? type) => type switch
    {
        "task_started" or "turn_started" => entry with
        {
            Kind = EventKind.TurnStarted, ActivityKind = ActivityKind.Turn,
            Label = "Turn", StartedAt = Seconds(payload, "started_at")
        },
        "task_complete" or "turn_completed" => entry with
        {
            Kind = EventKind.TurnCompleted, ActivityKind = ActivityKind.Turn, Label = "Turn",
            StartedAt = Seconds(payload, "started_at"), EndedAt = Seconds(payload, "completed_at"),
            Status = payload.Field("error").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "completed" : "failed"
        },
        "turn_aborted" => entry with
        {
            Kind = EventKind.TurnCancelled, ActivityKind = ActivityKind.Turn, Label = "Turn", Status = "cancelled"
        },
        "item_completed" => ParseCompletedItem(entry, payload),
        "token_count" => TokenEntry(entry, payload.Field("info").Field("total_token_usage"), null),
        "error" => Marker(entry, ActivityKind.Unknown, "Error") with { Status = "failed" },
        "context_compacted" => Marker(entry, ActivityKind.ContextCompaction, "Context compaction"),
        _ => entry
    };

    private static TelemetryEvent ParseResponseItem(TelemetryEvent entry, JsonElement payload, string? type) => type switch
    {
        "function_call" or "custom_tool_call" => ParseRequestedTool(entry, payload),
        "function_call_output" or "custom_tool_call_output" => entry with
        {
            Kind = EventKind.ToolResult, OperationId = NonEmpty(payload.String("call_id")),
            Communication = ReadSpawnResult(payload)
        },
        "agent_message" => CommunicationMarker(entry, ReadAgentMessage(payload)),
        _ => entry
    };

    private static TelemetryEvent ParseCompletedItem(TelemetryEvent entry, JsonElement payload)
    {
        var item = payload.Field("item");
        var type = item.String("type");
        entry = entry with { SourceType = $"{entry.SourceType}/{type ?? "unknown"}" };
        var status = KnownStatus(item.String("status"));
        var activity = type switch
        {
            "CommandExecution" => ActivityKind.CommandExecution,
            "McpToolCall" or "Extension" => ActivityKind.ToolExecution,
            "FileChange" => ActivityKind.FileEditing,
            "CollabAgentToolCall" when item.String("tool") == "wait" => ActivityKind.WaitingForAgents,
            "CollabAgentToolCall" => ActivityKind.AgentCommunication,
            "AgentMessage" => ActivityKind.Response,
            _ => ActivityKind.Unknown
        };

        if (type == "SubAgentActivity")
        {
            var action = item.String("kind");
            var subject = item.String("agent_thread_id");
            var addressesAgent = action is "started" or "interacted" or "interrupted";
            return Marker(entry, ActivityKind.AgentActivity, action switch
            {
                "started" => "Subagent started",
                "completed" => "Subagent task completed",
                "interacted" => "Subagent interaction",
                "interrupted" => "Subagent interrupted",
                _ => "Subagent event"
            }) with
            {
                ObservedAt = ValidMilliseconds(payload.Number("completed_at_ms")) ?? entry.ObservedAt,
                OperationId = addressesAgent ? item.String("id") : null,
                RelatedAgentId = subject,
                Communication = new(action switch
                {
                    "started" => CommunicationKind.AgentStarted,
                    "completed" => CommunicationKind.AgentTaskCompleted,
                    "interacted" => CommunicationKind.AgentInteraction,
                    "interrupted" => CommunicationKind.Interrupt,
                    _ => CommunicationKind.Unknown
                }, null, addressesAgent && NonEmpty(subject) is { } recipient ? [recipient] : [])
            };
        }

        if (activity == ActivityKind.Unknown)
            return entry;

        var exitCode = item.Number("exit_code");
        return entry with
        {
            Kind = EventKind.OperationCompleted,
            OperationId = NonEmpty(item.String("call_id")) ?? NonEmpty(item.String("id")),
            ActivityKind = activity,
            Label = type switch
            {
                "CommandExecution" => "Command",
                "McpToolCall" => McpToolLabel(item),
                "CollabAgentToolCall" => ToolLabel(item.String("tool")),
                "FileChange" => "File change",
                "AgentMessage" => "Response",
                _ => "Tool"
            },
            StartedAt = ValidMilliseconds(payload.Number("started_at_ms")),
            EndedAt = ValidMilliseconds(payload.Number("completed_at_ms")),
            Status = exitCode is not null and not 0 ? "failed" : status,
            Communication = type == "CollabAgentToolCall" ? ReadCompletedCommunication(item) : null,
            ExitCode = exitCode is >= int.MinValue and <= int.MaxValue ? (int?)exitCode : null,
            FileAccesses = status == "completed" ? FileAccesses(item, type, exitCode) : null
        };
    }

    private static TelemetryEvent Marker(TelemetryEvent entry, ActivityKind kind, string label) =>
        entry with { Kind = EventKind.Marker, ActivityKind = kind, Label = label };

    private static TelemetryEvent TokenEntry(TelemetryEvent entry, JsonElement usage, string? responseId)
    {
        var input = Count("input_tokens");
        var output = Count("output_tokens");
        var total = Count("total_tokens") ??
            (input is { } knownInput && output is { } knownOutput && knownInput <= long.MaxValue - knownOutput
                ? knownInput + knownOutput : null);
        return entry with
        {
            Kind = EventKind.Tokens, TotalTokens = total, OperationId = responseId,
            TokenUsage = new(input, Count("cached_input_tokens") ?? Count("cache_read_input_tokens"), output,
                Count("reasoning_output_tokens"), total)
        };

        long? Count(string name) => usage.Number(name) is >= 0 and var count ? count : null;
    }

    private static string? KnownStatus(string? value) => value switch
    {
        "completed" or "failed" or "declined" or "cancelled" or "inProgress" or "in_progress" or "interrupted" => value,
        _ => null
    };

    private static ActivityKind ToolKind(string? name) => name switch
    {
        "spawn_agent" or "send_input" or "close_agent" or "resume_agent" => ActivityKind.AgentCommunication,
        "exec_command" or "shell" or "shell_command" => ActivityKind.CommandExecution,
        "apply_patch" => ActivityKind.FileEditing,
        _ => ActivityKind.ToolExecution
    };

    private static string? McpToolLabel(JsonElement item)
    {
        var server = ToolLabel(item.String("server"));
        var tool = ToolLabel(item.String("tool"));
        return server is not null && tool is not null && !server.Contains("__", StringComparison.Ordinal)
            ? $"mcp__{server}__{tool}" : tool;
    }

    private static string? ToolLabel(string? value) =>
        value is { Length: > 0 and <= 80 } && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.') ? value : null;

    private static long? ValidMilliseconds(long? value) =>
        value is >= -62135596800000 and <= 253402300799999 ? value : null;

    private static long? Seconds(JsonElement value, string name) =>
        value.Number(name) is >= -62135596800 and <= 253402300799 ? value.Number(name) * 1000 : null;

    private static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? String(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static long? Number(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Number } property && property.TryGetInt64(out var number)
            ? number : null;
}

