using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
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
        terminalViewNotice = (message, StatusScope.Sidebar);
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
        if (terminalViewNotice.Text == NotificationCenter.StaleSessionNotice) terminalViewNotice = default;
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
                    if (shown.FindPlacement(id) is { } live)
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
            row.Display(agent, placement, snapshot.Backstage.Count(scope.Contains), id == viewed);
            index++;
        }
        while (rows.Count > index) rows.RemoveAt(rows.Count - 1);
    }
}
