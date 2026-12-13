namespace Porchlight.Core;

/// <summary>Raises user actions on the notification center's owner thread.</summary>
public interface IInAppNotificationChannel : IAsyncDisposable
{
    event Action<TerminalRef>? Activated;
    event Action<TerminalRef>? Dismissed;
    /// <summary>Withdraw any existing card for the newly ready pane. Later arrivals for it remain hidden while it is viewed.</summary>
    void SetViewed(TerminalRef? target);
    void Show(AgentNotification notification, bool announce);
    void Withdraw(TerminalRef target);
    void WithdrawAll();
}
