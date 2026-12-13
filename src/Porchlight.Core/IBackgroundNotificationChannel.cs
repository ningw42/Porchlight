namespace Porchlight.Core;

/// <summary>Raises toast activation on the notification center's owner thread.</summary>
public interface IBackgroundNotificationChannel : IAsyncDisposable
{
    event Action<TerminalRef>? Activated;
    void Show(AgentNotification notification);
    void Withdraw(TerminalRef target);
    void WithdrawAll();
}
