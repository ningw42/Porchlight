using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    // Only the ready pane is being viewed. A selection still waiting to attach is not seen.
    TerminalSessionId? viewed, shownViewed;
    TerminalSessionId? ReadyPane => terminalViewHost?.Mounted?.Retiring == false ? viewed : null;
    bool mainActive, settingsActive;

    void SizeAttentionBadge(object sender, SizeChangedEventArgs e)
    {
        const double gap = 4;
        double trailingSpace = (AgentsMode.ActualWidth - AgentsLabel.ActualWidth) / 2;
        // Extend the zero-width column into the spare half, leaving clearance at both ends.
        BadgeSlot.Margin = new(gap, 0, -Math.Max(gap, trailingSpace - gap), 0);
    }

    void ActivateNotification(NotificationActivation activation)
    {
        if (closing) return;
        // Select before restoring: a synchronous activation must not watch the outgoing pane.
        switch (activation)
        {
            case NotificationActivation.Navigate(var id, _):
                if (shown.FindPlacement(id) == null) RefreshSnapshot();
                JumpTo(id);
                break;
            case NotificationActivation.Unavailable(var message, _):
                ShowUnavailable(message);
                break;
        }
        if (!activation.FromBackground) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        PInvoke.SetForegroundWindow((HWND)WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (activation is not NotificationActivation.Navigate target || requested != target.SessionId) return;
        if (ReadyPane == target.SessionId) RestorePaneFocus(terminalViewHost?.Mounted);
        else focusOnReady = (activeToken, WindowFocusMarker());
    }

    void ShowUnavailable(string message)
    {
        windowNotice = (message, StatusScope.Sidebar);
        ShowStatus(message);
        UpdatePaneStatus(oneShot: true);
    }

    void JumpTo(TerminalSessionId id)
    {
        if (closing) return;
        if (!Connected || shown.FindPlacement(id) == null)
        {
            ShowUnavailable(NotificationCenter.StaleSessionNotice);
            return;
        }
        Apply(selection.FocusPane(id));
        DismissCard();
        if (Status.Text == NotificationCenter.StaleSessionNotice) ShowStatus();
        if (windowNotice.Text == NotificationCenter.StaleSessionNotice) windowNotice = default;
        ExpandMachine(selection.Machine!.Value);
        if (viewed == id && mainActive) RestorePaneFocus(terminalViewHost?.Mounted);
    }

    void SyncNotifications()
    {
        if (closing) return;
        notifications?.Sync(new(mainActive, settingsActive,
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }, card != null, ReadyPane));
        // Watching and moving the current-pane marker can invalidate the roster independently.
        if (!updatingSelection && viewed != shownViewed) refreshes?.Post();
    }

    readonly AgentRoster roster = new();

    void ShowAgents(MultiplexerSnapshot snapshot)
    {
        shownViewed = viewed;
        var agents = snapshot.Agents;
        int count = agents.Count(a => a.NeedsAttention);
        AttentionBadge.Value = count;
        AttentionBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(AgentsMode, count switch {
            0 => "Agents", 1 => "Agents, 1 needs attention", _ => $"Agents, {count} need attention"
        });
        var groups = roster.Project(agents);
        AgentEmpty.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var panels = AgentGroups.Children;
        var existing = panels.Cast<AgentStateGroup>().ToDictionary(g => g.Status);
        var rows = existing.Values.SelectMany(g => g.Rows.Cast<AgentRow>()).ToDictionary(r => r.SessionId);
        var destinations = agents.ToDictionary(a => a.SessionId, a => a.Status);
        var focused = rows.Count == 0 ? null : WindowFocusMarker() as Button;
        var focusState = focused?.FocusState ?? FocusState.Unfocused;

        // Detach departures first so a move in either direction leaves neighboring rows mounted.
        foreach (var panel in existing.Values)
        {
            for (int i = panel.Rows.Count - 1; i >= 0; --i)
                if (!destinations.TryGetValue(((AgentRow)panel.Rows[i]).SessionId, out var status) || status != panel.Status)
                    panel.Rows.RemoveAt(i);
            if (!groups.Any(g => g.Status == panel.Status)) panels.Remove(panel);
        }
        for (int i = 0; i < groups.Count; ++i)
        {
            var group = groups[i];
            if (!existing.TryGetValue(group.Status, out var panel))
            {
                panel = new AgentStateGroup(group, roster);
                if (group.Status == AgentStatus.Working) panel.TrackWorkingRing(uiSettings, Sidebar, AgentRoster);
                panels.Insert(i, panel);
            }
            panel.Display(group.Count);
            for (int j = 0; j < group.Count; ++j)
            {
                var agent = group.Members[j];
                var id = agent.SessionId;
                if (!rows.TryGetValue(id, out var row)) row = CreateAgentRow(id);
                var placement = snapshot.FindPlacement(id)!;
                var scope = new BackstageScope(placement.Machine.Id, AgentTarget: id);
                row.Display(agent, placement, snapshot.Backstage.Count(scope.Contains), id == viewed);
                if (j < panel.Rows.Count && panel.Rows[j] == row) continue;
                if (panel.Rows.Contains(row)) panel.Rows.Remove(row);
                panel.Rows.Insert(j, row);
                if (group.IsExpanded && (focused == row || focused == row.Stack))
                {
                    // A newly inserted expander must present its content before the moved button can take focus.
                    panel.UpdateLayout();
                    focused.Focus(focusState);
                }
            }
        }
    }

    AgentRow CreateAgentRow(TerminalSessionId id)
    {
        var row = new AgentRow(id);
        row.Click += (_, _) => JumpTo(id);
        row.Stack.Click += (_, _) =>
        {
            if (shown.FindPlacement(id) is { } live)
                ShowPicker(row.Stack, new(live.Machine.Id, AgentTarget: id), FlyoutPlacementMode.RightEdgeAlignedTop);
        };
        return row;
    }
}
