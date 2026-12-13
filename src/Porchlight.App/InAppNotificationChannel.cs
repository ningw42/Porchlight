using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;

namespace Porchlight.App;

internal sealed class InAppNotificationChannel(Border host, UIElement shadowReceiver) : IInAppNotificationChannel
{
    readonly ThemeShadow shadow = new() { Receivers = { shadowReceiver } };
    readonly List<AgentNotification> newestFirst = [];
    TerminalRef? viewed;
    AgentNoticeCard? activationCard;

    public event Action<TerminalRef>? Activated;
    public event Action<TerminalRef>? Dismissed;

    public void SetViewed(TerminalRef? target)
    {
        viewed = target;
        newestFirst.RemoveAll(n => n.Target == target);
        Render();
    }

    public void Show(AgentNotification notice, bool announce)
    {
        newestFirst.RemoveAll(n => n.Target == notice.Target);
        newestFirst.Insert(0, notice);
        if (notice.Target != viewed) Render(announce ? notice : null);
    }

    public void Withdraw(TerminalRef target)
    {
        if (newestFirst.RemoveAll(n => n.Target == target) == 0) return;
        Render();
    }

    public void PreserveActivationClick()
    {
        if (activationCard != null || host.Child is not AgentNoticeCard card) return;
        activationCard = card;
        card.AfterActivationPress(() =>
        {
            if (activationCard != card) return;
            activationCard = null;
            Render();
        });
    }

    void Render(AgentNotification? announce = null)
    {
        if (activationCard != null)
        {
            if (announce != null) activationCard.Announce(announce);
            return;
        }
        var visible = newestFirst.Where(n => n.Target != viewed).ToArray();
        if (visible.Length == 0) { host.Child = null; return; }
        var top = visible.FirstOrDefault(n => n.Kind == NotificationKind.NeedsInput) ?? visible[0];
        if (host.Child is not AgentNoticeCard card || !ReferenceEquals(card.Notice, top))
            host.Child = card = new AgentNoticeCard(top, () => Activated?.Invoke(top.Target), () => Dismiss(top)) { Shadow = shadow };
        card.SetOverflow(visible.Length - 1);
        if (announce != null) card.Announce(announce);
    }

    void Dismiss(AgentNotification notice)
    {
        // Unlike a jump (which revalidates the target), a delayed × only clears this particular notice.
        if (newestFirst.Any(n => ReferenceEquals(n, notice))) Dismissed?.Invoke(notice.Target);
    }

    public void WithdrawAll() { activationCard = null; newestFirst.Clear(); host.Child = null; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
