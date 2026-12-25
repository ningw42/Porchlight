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
    }

    internal void Display(AgentSnapshot agent, PanePlacement placement, int backstageCount, bool current)
    {
        var title = placement.Session.Title;
        TitleText.Text = title;
        StackButton.Display("Agent", backstageCount);
        PromptText.Text = agent.RequestedInput.ToString();
        Prompt.Visibility = agent.RequestedInput == null ? Visibility.Collapsed : Visibility.Visible;
        ContextText.Text = $"{placement.Machine.DisplayName} · {placement.Space.DisplayName}";
        var programName = agent.Program.DisplayName;
        ProgramIcon.SetAgent(AgentIcon, agent.Program);
        CurrentMark.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(this, current ? "Current terminal" : "");
        var status = agent.Status == AgentStatus.NeedsInput ? AgentNoticeCopy.NeedsInput(agent.RequestedInput) : agent.Status.ToString();
        var caption = title != programName ? $"{title}, {programName}" : title;
        AutomationProperties.SetName(this, $"{status}, {caption}, {ContextText.Text}");
    }
}
