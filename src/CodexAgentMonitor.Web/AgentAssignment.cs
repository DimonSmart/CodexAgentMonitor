using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;

namespace CodexAgentMonitor.Web;

public static class AgentAssignment
{
    public static SessionCommunication? FindLatest(IReadOnlyList<SessionCommunication> interactions,
        IReadOnlyList<AgentSummary> agents, string agentId)
    {
        var candidates = interactions.Where(row => row.Details.Kind is CommunicationKind.Spawn or CommunicationKind.TaskAssignment)
            .Where(row => row.Details.Recipients.Any(recipient =>
            {
                var matches = agents.Where(agent => agent.Id == recipient || agent.Path == recipient).ToArray();
                return matches.Length == 1 && matches[0].Id == agentId;
            })).ToArray();
        if (candidates.Length == 0 || (candidates.Length > 1 && candidates.Any(row => row.At is null)))
            return null;
        var latest = candidates.Max(row => row.At);
        var matching = candidates.Where(row => row.At == latest).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }

    public static async Task<string?> ReadAsync(LocalTelemetryIndex index, DataOrigin origin, string sessionId,
        SessionCommunication assignment)
    {
        var message = assignment.Details.Message;
        if (origin == DataOrigin.Codex)
        {
            if (assignment.Id.StartsWith("operation:", StringComparison.Ordinal))
            {
                var parts = await index.ReadActivityOriginalsAsync(origin, sessionId, assignment.AgentId, assignment.Id, includeLarge: true);
                foreach (var part in parts.Where(part => part.Json is not null))
                    message ??= CodexCommunicationContent.Read(part.Json!).Message;
            }
            else if (await index.ReadOriginalEventAsync(origin, sessionId, assignment.AgentId, assignment.EventId) is { } json)
                message = CodexCommunicationContent.Read(json).Message;
        }
        return FormatTask(message);
    }
    public static string? FormatTask(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;

        return IsFernetToken(message)
            ? "Task content is encrypted and cannot be displayed."
            : EventRedaction.TextOrJson(message);
    }

    private static bool IsFernetToken(string message)
    {
        var token = message.Trim();
        if (token.Length < 98 || token[0] != 'g')
            return false;

        var payload = token.TrimEnd('=');
        var padding = (4 - payload.Length % 4) % 4;
        if (padding == 3 || (token.Length != payload.Length && token.Length - payload.Length != padding) ||
            payload.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return false;

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload.Replace('-', '+').Replace('_', '/') + new string('=', padding));
        }
        catch (FormatException)
        {
            return false;
        }

        // Fernet v0x80: version (1), timestamp (8), IV (16), ciphertext (16*n), HMAC (32).
        const int overhead = 1 + 8 + 16 + 32;
        return bytes.Length >= overhead + 16 && bytes[0] == 0x80 &&
            (bytes.Length - overhead) % 16 == 0 &&
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') == payload;
    }
}
