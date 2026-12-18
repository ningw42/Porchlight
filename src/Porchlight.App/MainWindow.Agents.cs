using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;
using AgentStatus = Porchlight.Multiplexer.AgentStatus;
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
        JumpTo(HerdrCoreMultiplexer.SessionIdOf(target));
        if (!fromBackground) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        PInvoke.SetForegroundWindow((HWND)WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (viewed == target) RestorePaneFocus(viewerHost?.Mounted);
    }

    void JumpTo(TerminalSessionId id)
    {
        if (closing) return;
        var catalog = shown.Directory;
        if (session == null || shown.Snapshot.FindPlacement(id) is not { } placement ||
            HerdrCoreMultiplexer.FindMachine(catalog, placement.Machine.Id) is not { } machine ||
            HerdrCoreMultiplexer.FindSpace(catalog, placement.Space.Id) is not { } space)
        {
            ShowStatus(viewerNotice = StaleAgentNotice);
            if (SidebarToggle.IsChecked != true) WorkspaceStatusHost.Visibility = Visibility.Visible;
            return;
        }
        if (Status.Text == StaleAgentNotice) ShowStatus();
        if (viewerNotice == StaleAgentNotice) viewerNotice = null;
        var target = HerdrCoreMultiplexer.TargetOf(id);
        ChooseTab(catalog, machine, space, target);
        ExpandMachine(placement.Machine.Id);
        ShowScope(shown);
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
        SyncWatch();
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
            var attention = shown.Snapshot.Agents.Where(a => a.NeedsAttention)
                .Select(a => (HerdrCoreMultiplexer.TargetOf(a.SessionId), a.Status == AgentStatus.NeedsInput ? NotificationKind.NeedsInput : NotificationKind.Done));
            if (appForeground) startupBacklog!.IntersectWith(attention);
            else startupBacklog = attention.ToHashSet();
            return;
        }
        var backlog = startupBacklog;
        startupBacklog = null;
        notifications.SetPresence(appForeground, ReadyPane, session?.DrainNotifications(), backlog);
    }

    void SyncWatch()
    {
        session?.Watch(mainActive && !closing ? ReadyPane : null);
        SyncNotifications();
        // Watch can publish asynchronously. Even if the ledger is unchanged, the current
        // pane marker may have moved. Never pull and repaint just the roster.
        if (!updatingSelection && !closing && viewed != shownViewed) refreshes?.Post();
    }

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
        AgentEmpty.Visibility = agents.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        var current = viewed == null ? (TerminalSessionId?)null : HerdrCoreMultiplexer.SessionIdOf(viewed);
        var rows = AgentRows.Children;
        var existing = rows.Cast<AgentRow>().ToDictionary(row => row.SessionId);
        int index = 0;
        foreach (var agent in agents)
        {
            var id = agent.SessionId;
            var placement = snapshot.FindPlacement(id)!;
            if (!existing.TryGetValue(id, out var row))
            {
                row = new AgentRow(id);
                row.Click += (_, _) => JumpTo(id);
                row.Stack.Click += (_, _) =>
                {
                    if (shown.Snapshot.FindPlacement(id) is { } live)
                        ShowPicker(row.Stack, new(live.Machine.Id, AgentTarget: id), FlyoutPlacementMode.RightEdgeAlignedTop);
                };
                rows.Insert(index, row);
            }
            else if (rows[index] != row)
            {
                rows.Remove(row);
                rows.Insert(index, row);
            }
            var scope = new BackstageScope(placement.Machine.Id, AgentTarget: id);
            row.Display(agent, placement, snapshot.Backstage.Count(scope.Contains), id == current);
            index++;
        }
        while (rows.Count > index) rows.RemoveAt(rows.Count - 1);
    }
}
