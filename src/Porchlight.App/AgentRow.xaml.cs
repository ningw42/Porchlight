using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class AgentRow : Button
{
    internal TerminalRef Target { get; }

    internal AgentRow(TerminalRef target)
    {
        InitializeComponent();
        Target = target;
        AutomationProperties.SetAutomationId(this, $"AgentRow-{target.MachineId}-{target.Address}");
    }

    internal void Display(Agent agent, int depth, bool current)
    {
        Margin = new(depth * 12, 0, 0, 0);
        var title = agent.Terminal.Title;
        var status = agent.Status == AgentStatus.NeedsInput
            ? agent.RequestedInput is { } input ? $"Needs input: {input}" : "Needs input"
            : agent.Status.ToString();
        StatusIcon.Glyph = agent.Status switch {
            AgentStatus.NeedsInput => "\uE7BA", AgentStatus.Done => "\uE73E", AgentStatus.Working => "\uE916", _ => "\uEA3A"
        };
        TitleText.Text = title;
        AppText.Text = title == agent.App ? "" : agent.App;
        PromptText.Text = status;
        PromptText.Visibility = agent.Status == AgentStatus.NeedsInput ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(StatusIcon, status);
        ContextText.Text = $"{agent.Machine.DisplayName} · {agent.Terminal.Space.DisplayName}";
        CurrentMark.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(this, current ? "Current terminal" : "");
        var caption = title == agent.App ? title : $"{title}, {agent.App}";
        AutomationProperties.SetName(this, $"{status}, {caption}, {ContextText.Text}");
    }
}
