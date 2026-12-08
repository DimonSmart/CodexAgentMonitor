using System.Text.Json;
using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Collector;

public sealed record CodexCommunicationContent(string? Message, string? Result)
{
    public static CodexCommunicationContent Read(string json) => CodexJsonlParser.ReadCommunicationContent(json);
}

internal static partial class CodexJsonlParser
{
    internal static CodexCommunicationContent ReadCommunicationContent(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var payload = root.Field("payload");
        var entry = new TelemetryEvent("", "", EventKind.Unknown, null);
        var communication = (root.String("type"), payload.String("type")) switch
        {
            ("inter_agent_communication", _) => ReadAgentMessage(payload),
            ("response_item", "agent_message") => ReadAgentMessage(payload),
            ("response_item", "function_call" or "custom_tool_call") => ParseRequestedTool(entry, payload).Communication,
            ("event_msg", "item_completed") when payload.Field("item").String("type") == "CollabAgentToolCall" =>
                ReadCompletedCommunication(payload.Field("item")),
            _ => null
        };
        var output = root.String("type") == "response_item" &&
            payload.String("type") is "function_call_output" or "custom_tool_call_output"
            ? Content(payload.Field("output")) : null;
        return new(communication?.Message, NonEmpty(output) ?? communication?.Result);
    }

    private static TelemetryEvent ParseRequestedTool(TelemetryEvent entry, JsonElement payload)
    {
        var tool = payload.String("name");
        var ns = payload.String("namespace");
        var kind = ns is "collaboration" or "multi_agent_v1" || (ns is null &&
            tool is "spawn_agent" or "send_input" or "resume_agent" or "wait_agent" or "close_agent")
            ? CommunicationType(tool) : CommunicationKind.Unknown;
        var communication = kind == CommunicationKind.Unknown ? null : ReadRequestedCommunication(payload, kind);
        return entry with
        {
            Kind = EventKind.ToolRequested,
            ActivityKind = communication is null ? ToolKind(tool)
                : kind == CommunicationKind.Wait ? ActivityKind.WaitingForAgents : ActivityKind.AgentCommunication,
            OperationId = NonEmpty(payload.String("call_id")),
            Label = ToolLabel(tool),
            Communication = communication
        };
    }

    private static AgentCommunication ReadRequestedCommunication(JsonElement payload, CommunicationKind kind)
    {
        var arguments = payload.Field("arguments");
        if (arguments.ValueKind != JsonValueKind.String)
            return FromArguments(arguments);
        try
        {
            using var document = JsonDocument.Parse(arguments.GetString()!);
            return FromArguments(document.RootElement);
        }
        catch (JsonException)
        {
            return new(kind, null, []);
        }

        AgentCommunication FromArguments(JsonElement args)
        {
            var targets = TextArray(args.Field("targets")).ToList();
            if (NonEmpty(args.String("target") ?? args.String("id")) is { } target)
                targets.Add(target);
            var message = NonEmpty(args.String("message") ?? args.String("prompt"));
            if (message is null && args.Field("items") is { ValueKind: JsonValueKind.Array } items)
                message = NonEmpty(string.Join('\n', items.EnumerateArray().Where(item => item.String("type") == "text")
                    .Select(item => NonEmpty(item.String("text"))).OfType<string>()));
            return new(kind, null, targets.Distinct(StringComparer.Ordinal).ToArray(),
                message);
        }
    }

    private static AgentCommunication? ReadSpawnResult(JsonElement payload)
    {
        var output = payload.String("output");
        if (output is not { Length: > 0 and <= 4096 } || !output.AsSpan().TrimStart().StartsWith("{"))
            return null;
        try
        {
            using var document = JsonDocument.Parse(output);
            var value = document.RootElement;
            var task = value.String("task_name");
            var agent = value.String("agent_id");
            var recipient = task?.StartsWith("/root/", StringComparison.Ordinal) == true ? task
                : Guid.TryParse(agent, out _) ? agent : null;
            return recipient is null ? null : new(CommunicationKind.Spawn, null, [recipient]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AgentCommunication ReadCompletedCommunication(JsonElement item)
    {
        var recipients = TextArray(item.Field("receiver_thread_ids")).ToList();
        if (item.Field("receiver_agents") is { ValueKind: JsonValueKind.Array } agents)
            recipients.AddRange(agents.EnumerateArray().Select(agent => NonEmpty(agent.String("thread_id"))).OfType<string>());
        var states = item.Field("agents_states");
        return new(CommunicationType(item.String("tool")), NonEmpty(item.String("sender_thread_id")),
            recipients.Distinct(StringComparer.Ordinal).ToArray(), NonEmpty(item.String("prompt")),
            states.ValueKind == JsonValueKind.Object && states.EnumerateObject().Any() ? states.GetRawText() : null);
    }

    private static AgentCommunication ReadAgentMessage(JsonElement payload)
    {
        var author = NonEmpty(payload.String("author"));
        var recipient = NonEmpty(payload.String("recipient"));
        var recipients = TextArray(payload.Field("other_recipients")).Prepend(recipient).OfType<string>();
        var content = payload.Field("content");
        var message = payload.String("content");
        if (content.ValueKind == JsonValueKind.Array)
        {
            var text = content.EnumerateArray().Where(item => item.String("type") == "input_text")
                .Select(item => NonEmpty(item.String("text"))).OfType<string>();
            message = string.Join('\n', text);
            if (author is not null && recipient is not null)
            {
                var heading = $"# {author} -> {recipient}";
                if (message == heading)
                    message = null;
                else if (message.StartsWith(heading + "\n", StringComparison.Ordinal))
                    message = message[heading.Length..].TrimStart('\r', '\n');
            }
        }
        return new(CommunicationKind.Message, author, recipients.Distinct(StringComparer.Ordinal).ToArray(), NonEmpty(message));
    }

    private static TelemetryEvent CommunicationMarker(TelemetryEvent entry, AgentCommunication communication) =>
        Marker(entry, ActivityKind.AgentCommunication, "Agent message") with { Communication = communication };

    private static CommunicationKind CommunicationType(string? tool) => tool switch
    {
        "spawn_agent" => CommunicationKind.Spawn,
        "followup_task" => CommunicationKind.TaskAssignment,
        "send_input" or "send_message" => CommunicationKind.Message,
        "wait" or "wait_agent" => CommunicationKind.Wait,
        "close_agent" or "stop_agent" => CommunicationKind.Close,
        "resume_agent" => CommunicationKind.Resume,
        "interrupt_agent" => CommunicationKind.Interrupt,
        _ => CommunicationKind.Unknown
    };

    private static IEnumerable<string> TextArray(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => NonEmpty(item.GetString())).OfType<string>() : [];

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
