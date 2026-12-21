using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class AgentRow : Button
{
    internal TerminalSessionId SessionId { get; }
    internal BackstageStack Stack => StackButton;

    internal AgentRow(TerminalSessionId sessionId)
    {
        InitializeComponent();
        SessionId = sessionId;
        AutomationProperties.SetAutomationId(this, $"AgentRow-{sessionId.Value}");
        AutomationProperties.SetAutomationId(StackButton, $"AgentBackstage-{sessionId.Value}");
        RegisterPropertyChangedCallback(IsPointerOverProperty, (_, _) => UpdateStackOpacity());
        StackButton.RegisterPropertyChangedCallback(IsPointerOverProperty, (_, _) => UpdateStackOpacity());
        GotFocus += (_, _) => UpdateStackOpacity();
        LostFocus += (_, _) => UpdateStackOpacity();
    }

    void UpdateStackOpacity() => StackButton.Opacity = IsPointerOver || StackButton.IsPointerOver ||
        FocusState != FocusState.Unfocused || StackButton.FocusState != FocusState.Unfocused ? 1 : 0.62;

    internal void Display(AgentSnapshot agent, PanePlacement placement, int backstageCount, bool current)
    {
        var title = placement.Session.Title;
        TitleText.Text = title;
        StackButton.Display("Agent", backstageCount);
        var request = agent.Status == AgentStatus.NeedsInput ? agent.RequestedInput : null;
        PromptText.Text = request.ToString();
        Prompt.Visibility = request == null ? Visibility.Collapsed : Visibility.Visible;
        ContextText.Text = $"{placement.Machine.DisplayName} · {placement.Space.DisplayName}";
        AppText.Text = agent.App;
        AppText.Visibility = title == agent.App ? Visibility.Collapsed : Visibility.Visible;
        CurrentMark.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(this, current ? "Current terminal" : "");
        var status = agent.Status == AgentStatus.NeedsInput ? AgentNoticeCopy.NeedsInput(request) : agent.Status.ToString();
        var caption = title == agent.App ? title : $"{title}, {agent.App}";
        AutomationProperties.SetName(this, $"{status}, {caption}, {ContextText.Text}");
    }
}
