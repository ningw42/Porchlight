using System.Collections.Immutable;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;
using Porchlight.Multiplexer;

namespace Porchlight.App;

internal sealed class InAppNotificationChannel(Border host, UIElement shadowReceiver, WindowOperations operations) : IInAppNotificationChannel
{
    readonly ThemeShadow shadow = new() { Receivers = { shadowReceiver } };
    InAppNoticeView? latest;
    AgentNoticeCard? activationCard;

    public void PreserveActivationClick()
    {
        if (activationCard != null || host.Child is not AgentNoticeCard card) return;
        activationCard = card;
        card.AfterActivationPress(() =>
        {
            if (activationCard != card) return;
            activationCard = null;
            DisplayLatest();
        });
    }

    public void Render(InAppNoticeView? view, ImmutableArray<AgentAttention> announcements)
    {
        latest = view;
        // An already-active window receives no PointerActivated event on press.
        if (host.Child is AgentNoticeCard { HasPointerCapture: true }) PreserveActivationClick();
        if (activationCard == null) DisplayLatest();
        if (host.Child is AgentNoticeCard card)
            foreach (var arrival in announcements) card.Announce(arrival);
    }

    void DisplayLatest()
    {
        if (latest == null) { host.Child = null; return; }
        var top = latest.Top;
        if (host.Child is not AgentNoticeCard card || !ReferenceEquals(card.Notice, top))
            host.Child = card = new AgentNoticeCard(top, () => operations.ActivateNotice(top.SessionId),
                () => operations.DismissNotice(top)) { Shadow = shadow };
        card.SetOverflow(latest.OverflowCount);
    }

    public ValueTask DisposeAsync()
    {
        activationCard = null;
        latest = null;
        host.Child = null;
        return ValueTask.CompletedTask;
    }
}
