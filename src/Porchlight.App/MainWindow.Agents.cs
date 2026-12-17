using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Porchlight.Core;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    const string StaleAgentNotice = "That terminal is no longer available.";
    // Only the ready pane is being viewed. A selection still waiting to attach is not seen.
    TerminalRef? viewed, shownViewed;
    TerminalRef? ReadyPane => card == null && viewerHost?.Mounted?.Retiring == false ? viewed : null;
    bool mainActive, settingsActive, settlingActivation;
    HashSet<(TerminalRef Target, NotificationKind Kind)>? startupBacklog;
    MachineDirectory? shownDirectory;
    IReadOnlyList<Agent>? shownAgents;

    void SizeAttentionBadge(object sender, SizeChangedEventArgs e)
    {
        const double gap = 4;
        double trailingSpace = (AgentsMode.ActualWidth - AgentsLabel.ActualWidth) / 2;
        // Extend the zero-width column into the spare half, leaving clearance at both ends.
        BadgeSlot.Margin = new(gap, 0, -Math.Max(gap, trailingSpace - gap), 0);
    }

    void DismissStaleFeedback(object sender, RoutedEventArgs e)
    {
        if (viewerNotice == StaleAgentNotice) viewerNotice = null;
        ShowStatus();
    }

    void ActivateNotification(TerminalRef target, bool fromBackground)
    {
        if (closing) return;
        // A synchronous window activation must see the new selection, not mark the outgoing pane seen.
        JumpTo(target);
        if (!fromBackground) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        PInvoke.SetForegroundWindow((HWND)WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (viewed == target) RestorePaneFocus(viewerHost?.Mounted);
    }

    void JumpTo(TerminalRef target)
    {
        if (closing) return;
        if (session?.Directory is not { } catalog ||
            catalog.LocateRoot(target) is not ({ } machine, { } space))
        {
            ShowStatus(viewerNotice = StaleAgentNotice);
            if (SidebarToggle.IsChecked != true) WorkspaceStatusHost.Visibility = Visibility.Visible;
            return;
        }
        if (Status.Text == StaleAgentNotice) ShowStatus();
        if (viewerNotice == StaleAgentNotice) viewerNotice = null;
        ChooseTab(machine, space, target);
        ExpandMachine(machine);
        ShowScope(catalog, machine, space);
        if (viewed == target && mainActive) RestorePaneFocus(viewerHost?.Mounted);
    }

    void ActivationChanged(bool activated)
    {
        if (closing) return;
        // WinUI deactivates the old window before activating the next. Stop watching immediately,
        // but let that handoff settle before delivering any notices as background arrivals.
        if (!activated && !settlingActivation)
        {
            settlingActivation = true;
            DispatcherQueue.TryEnqueue(() => { settlingActivation = false; SyncNotifications(); });
        }
        SyncWatchAndSidebar();
    }

    void SyncNotifications()
    {
        if (closing) return;
        bool appForeground = mainActive || (settingsActive && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized });
        if (settlingActivation && !appForeground) return;
        if (notifications == null)
        {
            // The ledger owns all pending edges. Only silence attention observed while away
            // that has remained uninterrupted since returning to the foreground.
            if (session == null || (appForeground && startupBacklog == null)) return;
            var attention = session.Agents.Where(a => a.NeedsAttention)
                .Select(a => (a.Target, a.Status == AgentStatus.NeedsInput ? NotificationKind.NeedsInput : NotificationKind.Done));
            if (appForeground) startupBacklog!.IntersectWith(attention);
            else startupBacklog = attention.ToHashSet();
            return;
        }
        var backlog = startupBacklog;
        startupBacklog = null;
        notifications.SetPresence(appForeground, ReadyPane, session?.DrainNotifications(), backlog);
    }

    void SyncWatchAndSidebar(MachineDirectory? directoryToShow = null)
    {
        session?.Watch(mainActive && !closing ? ReadyPane : null);
        SyncNotifications();
        var agents = session?.Agents ?? [];
        // Core publishes new immutable directories. If a reader update overtook this repaint,
        // its queued refresh will render both views; never mix a newer roster with the old tree.
        if (session != null && session.Directory != (directoryToShow ?? shownDirectory)) return;
        if (directoryToShow != null)
        {
            shownDirectory = directoryToShow;
            ShowMachineGroups(directoryToShow);
        }
        if (shownAgents == agents && shownViewed == viewed) return;
        shownAgents = agents; shownViewed = viewed;
        int count = agents.Count(a => a.NeedsAttention);
        AttentionBadge.Value = count;
        AttentionBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(AgentsMode, count switch {
            0 => "Agents", 1 => "Agents, 1 needs attention", _ => $"Agents, {count} need attention"
        });
        AgentEmpty.Visibility = agents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowAgentRows(agents);
    }

    void ShowAgentRows(IReadOnlyList<Agent> agents)
    {
        var rows = AgentRows.Children;
        var existing = rows.Cast<AgentRow>().ToDictionary(row => row.Target);
        int index = 0;
        foreach (var agent in agents)
        {
            var target = agent.Target;
            if (!existing.TryGetValue(target, out var row))
            {
                row = new AgentRow(target);
                row.Click += (_, _) => JumpTo(target);
                row.Stack.Click += (_, _) => ShowPicker(row.Stack, new(target.MachineId, AgentAddress: target.Address),
                    FlyoutPlacementMode.RightEdgeAlignedTop);
                rows.Insert(index, row);
            }
            else if (rows[index] != row)
            {
                rows.Remove(row);
                rows.Insert(index, row);
            }
            row.Display(agent, target == viewed);
            index++;
        }
        while (rows.Count > index) rows.RemoveAt(rows.Count - 1);
    }
}
