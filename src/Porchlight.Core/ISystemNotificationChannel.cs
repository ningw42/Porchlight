namespace Porchlight.Core;

/// <summary>Delivers foreground chimes and manages background toasts for agent notifications.</summary>
public interface ISystemNotificationChannel : IAsyncDisposable
{
    /// <summary>Raised on the notification center's owner thread when a user activates a toast.</summary>
    event Action<TerminalRef>? Activated;
    void Show(AgentNotification notification);
    void Chime(NotificationKind kind);
    void Withdraw(TerminalRef target);
    void WithdrawAll();
}
