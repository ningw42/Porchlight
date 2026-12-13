using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;

namespace Porchlight.App;

internal sealed class InAppNotificationChannel(Border host, UIElement shadowReceiver) : IInAppNotificationChannel
{
    readonly ThemeShadow shadow = new() { Receivers = { shadowReceiver } };
    readonly List<AgentNotification> newestFirst = [];

    public event Action<TerminalRef>? Activated;
    public event Action<TerminalRef>? Dismissed;

    public void Show(AgentNotification notice, bool announce)
    {
        newestFirst.RemoveAll(n => n.Target == notice.Target);
        newestFirst.Insert(0, notice);
        var card = Render();
        if (announce) card.Announce(notice);
    }

    public void Withdraw(TerminalRef target)
    {
        if (newestFirst.RemoveAll(n => n.Target == target) == 0) return;
        if (newestFirst.Count == 0) host.Child = null;
        else Render();
    }

    AgentNoticeCard Render()
    {
        var top = newestFirst.FirstOrDefault(n => n.Kind == NotificationKind.NeedsInput) ?? newestFirst[0];
        if (host.Child is not AgentNoticeCard card || !ReferenceEquals(card.Notice, top))
            host.Child = card = new AgentNoticeCard(top, () => Activated?.Invoke(top.Target), () => Dismiss(top)) { Shadow = shadow };
        card.SetOverflow(newestFirst.Count - 1);
        return card;
    }

    void Dismiss(AgentNotification notice)
    {
        // Unlike a jump (which revalidates the target), a delayed × only clears this particular notice.
        if (newestFirst.Any(n => ReferenceEquals(n, notice))) Dismissed?.Invoke(notice.Target);
    }

    public void WithdrawAll() { newestFirst.Clear(); host.Child = null; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
