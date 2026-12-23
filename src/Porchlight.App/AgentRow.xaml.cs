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
        UpdateStackOpacity();
    }

    void UpdateStackOpacity() => StackButton.Opacity = IsPointerOver || StackButton.IsPointerOver ||
        FocusState == FocusState.Keyboard || StackButton.FocusState == FocusState.Keyboard ? 1 : 0.62;

    internal void Display(AgentSnapshot agent, PanePlacement placement, int backstageCount, bool current)
    {
        var title = placement.Session.Title;
        TitleText.Text = title;
        StackButton.Display("Agent", backstageCount);
        PromptText.Text = agent.RequestedInput.ToString();
        Prompt.Visibility = agent.RequestedInput == null ? Visibility.Collapsed : Visibility.Visible;
        ContextText.Text = $"{placement.Machine.DisplayName} · {placement.Space.DisplayName}";
        var programName = agent.Program.DisplayName;
        var showProgramName = title != programName;
        AppText.Text = programName;
        AppText.Visibility = showProgramName ? Visibility.Visible : Visibility.Collapsed;
        CurrentMark.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(this, current ? "Current terminal" : "");
        var status = agent.Status == AgentStatus.NeedsInput ? AgentNoticeCopy.NeedsInput(agent.RequestedInput) : agent.Status.ToString();
        var caption = showProgramName ? $"{title}, {programName}" : title;
        AutomationProperties.SetName(this, $"{status}, {caption}, {ContextText.Text}");
    }
}
