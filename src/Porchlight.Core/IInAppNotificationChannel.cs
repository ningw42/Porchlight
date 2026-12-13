namespace Porchlight.Core;

/// <summary>Raises user actions on the notification center's owner thread.</summary>
public interface IInAppNotificationChannel : IAsyncDisposable
{
    event Action<TerminalRef>? Activated;
    event Action<TerminalRef>? Dismissed;
    void Show(AgentNotification notification, bool announce);
    void Withdraw(TerminalRef target);
    void WithdrawAll();
}
