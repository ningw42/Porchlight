namespace Porchlight.Core;

public enum AgentStatus { NeedsInput, Done, Working, Idle }
public enum InputRequest { Permission, Question, Auth }
public sealed record Agent(TerminalRef Target, Machine Machine, LiveTerminal Terminal, string App, AgentStatus Status,
    InputRequest? RequestedInput, ulong? StatusMs, IReadOnlyList<BackstageTerminal> Backstage)
{
    public bool NeedsAttention => Status is AgentStatus.NeedsInput or AgentStatus.Done;
}
public enum NotificationKind { NeedsInput, Done }
public sealed record AgentNotification(TerminalRef Target, NotificationKind Kind, InputRequest? RequestedInput, string App,
    string MachineName, string SpaceName, string Title);
public sealed record NotificationChange(TerminalRef Target, AgentNotification? Notification);

internal sealed record AgentReport(AgentStatus? State = null, InputRequest? Kind = null, ulong? StatusMs = null,
    ulong Turn = 0, ulong? Seen = null)
{
    // Timestamp and prompt kind affect presentation, not the supervised turn.
    public bool SameSupervision(AgentReport other) => State == other.State && Turn == other.Turn && Seen == other.Seen;
}
