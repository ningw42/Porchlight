using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class AgentRow : Button
{
    internal TerminalSessionId SessionId { get; }

    internal AgentRow(TerminalSessionId sessionId)
    {
        InitializeComponent();
        SessionId = sessionId;
        AutomationProperties.SetAutomationId(StackButton, $"AgentBackstage-{sessionId.Value}");
        RegisterPropertyChangedCallback(IsPointerOverProperty, (_, _) => RevealStack());
        GotFocus += (_, _) => RevealStack();
        LostFocus += (_, _) => RevealStack();
        AutomationProperties.SetAutomationId(this, $"AgentRow-{sessionId.Value}");
    }

    internal BackstageStack Stack => StackButton;

    void RevealStack()
    {
        bool reveal = StackButton.Visibility == Visibility.Visible && (IsPointerOver ||
            FocusState != FocusState.Unfocused || StackButton.FocusState != FocusState.Unfocused);
        StackButton.IsHitTestVisible = reveal;
        StackButton.Opacity = reveal ? 1 : 0;
        AppText.Visibility = reveal ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void Display(AgentSnapshot agent, PanePlacement placement, int backstageCount, bool current)
    {
        StackButton.Display("Agent", backstageCount);
        RevealStack();
        var title = placement.Session.Title;
        var status = agent.Status == AgentStatus.NeedsInput
            ? AgentNoticeCopy.NeedsInput(agent.RequestedInput)
            : agent.Status.ToString();
        StatusIcon.Glyph = agent.Status switch {
            AgentStatus.NeedsInput => "\uE7BA", AgentStatus.Done => "\uE73E", AgentStatus.Working => "\uE916", _ => "\uEA3A"
        };
        TitleText.Text = title;
        AppText.Text = title == agent.App ? "" : agent.App;
        PromptText.Text = status;
        PromptText.Visibility = agent.Status == AgentStatus.NeedsInput ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(StatusIcon, status);
        ContextText.Text = $"{placement.Machine.DisplayName} · {placement.Space.DisplayName}";
        CurrentMark.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(this, current ? "Current terminal" : "");
        var caption = title == agent.App ? title : $"{title}, {agent.App}";
        AutomationProperties.SetName(this, $"{status}, {caption}, {ContextText.Text}");
    }
}
