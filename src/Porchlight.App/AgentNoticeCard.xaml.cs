using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class AgentNoticeCard : Grid
{
    internal AgentNotification Notice { get; }

    internal AgentNoticeCard(AgentNotification notice, Action activate, Action dismiss)
    {
        InitializeComponent();
        Notice = notice;
        TypeBar.Style = (Style)Resources[notice.Kind == NotificationKind.NeedsInput ? "NeedsInputBar" : "DoneBar"];
        var text = FormatNoticeText(notice);
        (Eyebrow.Text, NoticeTitle.Text, NoticeContext.Text) = text;
        AutomationProperties.SetName(ActivateNotice, text.AccessibleName);
        ActivateNotice.Click += (_, _) => activate();
        DismissNotice.Click += (_, _) => dismiss();
    }

    internal void SetOverflow(int count)
    {
        NoticeOverflow.Text = $"+{count} more";
        OverflowPill.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Announce(AgentNotification arrival)
    {
        FrameworkElementAutomationPeer.CreatePeerForElement(ActivateNotice)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.All, FormatNoticeText(arrival).AccessibleName, "AgentNotice");
    }

    readonly record struct NoticeText(string Eyebrow, string Title, string Context)
    {
        public string AccessibleName => $"{Eyebrow}, {Title}, {Context}";
    }

    static NoticeText FormatNoticeText(AgentNotification notice)
    {
        var status = notice.Kind == NotificationKind.Done ? "Done" :
            notice.RequestedInput is { } input ? $"Needs input: {input}" : "Needs input";
        var title = string.IsNullOrEmpty(notice.Title) ? notice.App : notice.Title;
        return new(title == notice.App ? status : $"{notice.App} · {status}", title, $"{notice.MachineName} · {notice.SpaceName}");
    }
}
