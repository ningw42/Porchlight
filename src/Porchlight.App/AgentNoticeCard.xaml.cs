using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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
        ProgramIcon.SetAgent(NoticeIcon, notice.Program);
        var copy = SystemAgentNotice.From(notice);
        Eyebrow.Text = copy.StatusText();
        NoticeTitle.Text = notice.Title;
        NoticeContext.Text = copy.Context();
        AutomationProperties.SetName(ActivateNotice, AccessibleName(copy, notice.Title));
        ActivateNotice.Click += (_, _) => activate();
        DismissNotice.Click += (_, _) => dismiss();
    }

    // IsPressed can turn false during a drag outside the button, before release.
    internal bool HasPointerCapture => ActivateNotice.PointerCaptures?.Count > 0 || DismissNotice.PointerCaptures?.Count > 0;

    internal void AfterActivationPress(Action finished)
    {
        // Pointer activation precedes the routed press. Let input reach the button first.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, CheckCapture);

        void CheckCapture()
        {
            if (!HasPointerCapture) { finished(); return; }
            PointerEventHandler? lost = null;
            lost = (_, _) =>
            {
                RemoveHandler(PointerCaptureLostEvent, lost);
                DispatcherQueue.TryEnqueue(CheckCapture); // Click completes in the release dispatch.
            };
            AddHandler(PointerCaptureLostEvent, lost, handledEventsToo: true);
        }
    }

    internal void SetOverflow(int count)
    {
        NoticeOverflow.Text = $"+{count} more";
        OverflowPill.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Announce(AgentAttention arrival)
    {
        FrameworkElementAutomationPeer.CreatePeerForElement(ActivateNotice)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.All,
            AccessibleName(SystemAgentNotice.From(arrival), arrival.Title), "AgentNotice");
    }

    static string AccessibleName(SystemAgentNotice copy, string title) =>
        $"{(title == copy.App ? copy.StatusText() : copy.Heading())}, {title}, {copy.Context()}";
}
