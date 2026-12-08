namespace CodexAgentMonitor.Core;

public enum CommunicationKind
{
    Unknown, Spawn, TaskAssignment, Message, Result, Wait, Close, Resume, Interrupt,
    AgentStarted, AgentTaskCompleted, AgentInteraction
}

public sealed record AgentCommunication(CommunicationKind Kind, string? Initiator, IReadOnlyList<string> Recipients,
    string? Message = null, string? Result = null);
