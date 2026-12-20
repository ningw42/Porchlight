using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class AgentNoticeCard : Grid
{
    internal AgentAttention Notice { get; }

    internal AgentNoticeCard(AgentAttention notice, Action activate, Action dismiss)
    {
        InitializeComponent();
        Notice = notice;
        TypeBar.Style = (Style)Resources[notice.Kind == AttentionKind.NeedsInput ? "NeedsInputBar" : "DoneBar"];
        var text = FormatNoticeText(notice);
        (Eyebrow.Text, NoticeTitle.Text, NoticeContext.Text) = text;
        AutomationProperties.SetName(ActivateNotice, text.AccessibleName);
        ActivateNotice.Click += (_, _) => activate();
        DismissNotice.Click += (_, _) => dismiss();
    }

    internal void AfterActivationPress(Action finished)
    {
        // Pointer activation precedes the routed press. Let input reach the button first.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            var button = ActivateNotice.IsPressed ? ActivateNotice : DismissNotice.IsPressed ? DismissNotice : null;
            if (button == null) { finished(); return; }
            long token = 0;
            token = button.RegisterPropertyChangedCallback(Button.IsPressedProperty, (_, _) =>
            {
                if (button.IsPressed) return;
                button.UnregisterPropertyChangedCallback(Button.IsPressedProperty, token);
                DispatcherQueue.TryEnqueue(finished.Invoke); // Click completes in the release dispatch.
            });
        });
    }

    internal void SetOverflow(int count)
    {
        NoticeOverflow.Text = $"+{count} more";
        OverflowPill.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Announce(AgentAttention arrival)
    {
        FrameworkElementAutomationPeer.CreatePeerForElement(ActivateNotice)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.All, FormatNoticeText(arrival).AccessibleName, "AgentNotice");
    }

    readonly record struct NoticeText(string Eyebrow, string Title, string Context)
    {
        public string AccessibleName => $"{Eyebrow}, {Title}, {Context}";
    }

    static NoticeText FormatNoticeText(AgentAttention notice)
    {
        var copy = SystemAgentNotice.From(notice);
        return new(notice.Title == notice.App ? copy.StatusText() : copy.Heading(), notice.Title, copy.Context());
    }
}
