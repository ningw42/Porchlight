namespace Porchlight.Core;

public sealed record TerminalRef(string MachineId, string Address);
public enum AgentStatus { NeedsInput, Done, Working, Idle }
public enum InputRequest { Permission, Question, Auth }
public sealed record Agent(TerminalRef Target, HerdMachine Machine, LiveTerminal Terminal, string App, AgentStatus Status,
    InputRequest? RequestedInput, ulong? StatusMs, IReadOnlyList<Agent> SubAgents)
{
    // An orphan is a roster root, but still does not request attention independently.
    public bool NeedsAttention => Terminal.Report.Parent == null && Status is AgentStatus.NeedsInput or AgentStatus.Done;
}
public enum NotificationKind { NeedsInput, Done }
public sealed record AgentNotification(TerminalRef Target, NotificationKind Kind, InputRequest? RequestedInput, string App,
    string MachineName, string SpaceName, string Title);
public sealed record NotificationChange(TerminalRef Target, AgentNotification? Notification);

internal sealed record AgentReport(AgentStatus? State = null, InputRequest? Kind = null, ulong? StatusMs = null,
    ulong Turn = 0, string? Parent = null, ulong? Seen = null);
