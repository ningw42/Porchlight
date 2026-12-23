using Porchlight.Multiplexer;

namespace Porchlight.Core;

/// <summary>Only these fields may reach OS notifications or diagnostic logs. Never include terminal titles.</summary>
public sealed record SystemAgentNotice(TerminalSessionId SessionId, AttentionKind Kind, InputRequest? RequestedInput,
    string App, string MachineName, string SpaceName)
{
    public TerminalSessionId SessionId { get; } = SessionId != default ? SessionId : throw new ArgumentException(nameof(SessionId));
    public AttentionKind Kind { get; } = Enum.IsDefined(Kind) ? Kind : throw new ArgumentOutOfRangeException(nameof(Kind));
    public InputRequest? RequestedInput { get; } = RequestedInput switch {
        null => null,
        { } request when Kind == AttentionKind.NeedsInput && Enum.IsDefined(request) => request,
        _ => throw new ArgumentException(nameof(RequestedInput))
    };
    public string App { get; } = App ?? throw new ArgumentNullException(nameof(App));
    public string MachineName { get; } = MachineName ?? throw new ArgumentNullException(nameof(MachineName));
    public string SpaceName { get; } = SpaceName ?? throw new ArgumentNullException(nameof(SpaceName));

    public static SystemAgentNotice From(AgentAttention attention) => new(attention.SessionId, attention.Kind,
        attention.RequestedInput, attention.Program.DisplayName, attention.MachineName, attention.SpaceName);
}

/// <summary>Delivers foreground chimes and manages background toasts for agent notifications.</summary>
public interface ISystemNotificationChannel : IAsyncDisposable
{
    event Action<TerminalSessionId>? Activated;
    void Show(SystemAgentNotice notice, NotificationSound sound);
    void Chime(NotificationSound sound);
    void Withdraw(TerminalSessionId sessionId);
    void WithdrawAll();
}
