using System.Text.Json;
using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Collector;

public sealed record CodexFileChange(string? Content, string? MoveTo)
{
    public static CodexFileChange? Read(string json, string path) => CodexJsonlParser.ReadFileChange(json, path);
}

internal static partial class CodexJsonlParser
{
    private static IReadOnlyList<ObservedFileAccess>? FileAccesses(JsonElement item, string? type, long? exitCode)
    {
        if (type == "FileChange" && exitCode is null or 0 &&
            item.Field("changes") is { ValueKind: JsonValueKind.Object } changes)
        {
            return changes.EnumerateObject().Where(change => !string.IsNullOrWhiteSpace(change.Name))
                .Select(change => ReadChangeKind(change.Value) is { } kind
                    ? new ObservedFileAccess(change.Name, kind, HasChangeDetails(change.Value, kind))
                    : null)
                .OfType<ObservedFileAccess>().ToArray();
        }

        if (type == "CommandExecution" && exitCode == 0 &&
            item.Field("parsed_cmd") is { ValueKind: JsonValueKind.Array } commands)
        {
            // In a compound command, the process exit code may belong to a different step.
            if (commands.GetArrayLength() == 1 && commands[0].String("type") == "read" &&
                commands[0].String("path") is { } path && !string.IsNullOrWhiteSpace(path))
                return [new(ResolveReadPath(path, item.String("cwd")), FileOperationKind.Read)];
        }

        return null;
    }

    private static string ResolveReadPath(string path, string? directory)
    {
        if (directory is null || !Path.IsPathFullyQualified(directory) || Path.IsPathRooted(path))
            return path;
        try
        {
            return Path.GetFullPath(path, directory);
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    internal static CodexFileChange? ReadFileChange(string json, string path)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var payload = root.Field("payload");
        var item = payload.Field("item");
        if (root.String("type") != "event_msg" || payload.String("type") != "item_completed" ||
            item.String("type") != "FileChange" || item.String("status") != "completed")
            return null;

        var change = item.Field("changes").Field(path);
        return ReadChangeKind(change) is { } kind ? ReadChange(change, kind) : null;
    }

    private static FileOperationKind? ReadChangeKind(JsonElement change) => change.String("type") switch
    {
        "add" => FileOperationKind.Create,
        "update" => FileOperationKind.Write,
        "delete" => FileOperationKind.Delete,
        _ => null
    };

    private static CodexFileChange? ReadChange(JsonElement change, FileOperationKind kind)
    {
        var content = change.String(ContentProperty(kind));
        var moveTo = kind == FileOperationKind.Write ? change.String("move_path") : null;
        return content is null && moveTo is null ? null : new(content, moveTo);
    }

    private static bool HasChangeDetails(JsonElement change, FileOperationKind kind) =>
        change.Field(ContentProperty(kind)).ValueKind == JsonValueKind.String ||
        kind == FileOperationKind.Write && change.Field("move_path").ValueKind == JsonValueKind.String;

    private static string ContentProperty(FileOperationKind kind) =>
        kind == FileOperationKind.Write ? "unified_diff" : "content";
}
