namespace Porchlight.Core;

public enum ChannelScope { Foreground, Background, Always }

/// <summary>Raises user actions on the notification center's owner thread.</summary>
public interface INotificationChannel : IAsyncDisposable
{
    ChannelScope Scope { get; }
    event Action<TerminalRef>? Activated;
    event Action<TerminalRef>? Dismissed;
    void Show(AgentNotification notification);
    void Withdraw(TerminalRef target);
    void WithdrawAll();
}
