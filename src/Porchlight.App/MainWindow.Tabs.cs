using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    // Reuse headers from at most one displaced strip; never cache a space's membership.
    TabViewItem[] shownTabs = [], previousStrip = [];
    readonly HashSet<TabId> closingTabs = [];
    SelectedTabExit? selectedExit;
    object? closeFocus;

    bool CloseHasFocus => closeFocus != null && WorkspaceFocus() == closeFocus;

    TabHandoff? ReconcileExit(MachineDirectory catalog)
    {
        var handoff = selectedExit?.Reconcile(catalog, shown.Directory);
        if (card != null && handoff != null) return handoff with { Focus = HandoffFocus.None };
        // A delayed × must not adopt a control the user focused while waiting for the kill or prune.
        if (handoff?.Focus != HandoffFocus.FromSelection) return handoff;
        var current = WorkspaceFocus();
        return current == null || current == closeFocus || current == releasedPaneFocus ||
            ReferenceEquals(current, viewerHost?.Host) || current == TerminalTabs.SelectedItem
            ? handoff : handoff with { Focus = HandoffFocus.None };
    }

    // A title change must not replace the native tab or steal keyboard focus.
    void ShowTerminalTabs(IReadOnlyList<TabSnapshot> tabs)
    {
        if (!Connected) previousStrip = [];
        var existing = shownTabs.ToDictionary(tab => (TabId)tab.Tag);
        foreach (var tab in previousStrip) existing.TryAdd((TabId)tab.Tag, tab);
        var next = new TabViewItem[tabs.Count];
        var selectedId = requested is { } id ? shown.Snapshot.FindPlacement(id)?.Tab.Id : null;
        TabViewItem? selected = null;
        for (int i = 0; i < tabs.Count; ++i)
        {
            var item = tabs[i];
            if (!existing.TryGetValue(item.Id, out var tab))
            {
                tab = new TabViewItem { Tag = item.Id, MaxWidth = 240 };
                tab.Tapped += (_, _) =>
                {
                    if (selection.AwaitingCreatedSelection && ReferenceEquals(TerminalTabs.SelectedItem, tab) && tab.Tag is TabId tapped)
                        ChooseTab(tapped);
                    else DismissCard();
                };
                AutomationProperties.SetAutomationId(tab, $"TerminalTab-{item.Id.Value}");
            }
            next[i] = tab;
            tab.IsClosable = shown.Snapshot.Capabilities.CanCloseTab && !closingTabs.Contains(item.Id);
            if (!Equals(tab.Header, item.Title)) tab.Header = item.Title;
            if (AutomationProperties.GetName(tab) != item.AccessibleLabel)
            {
                AutomationProperties.SetName(tab, item.AccessibleLabel);
                ToolTipService.SetToolTip(tab, item.AccessibleLabel);
            }
            if (item.Id == selectedId) selected = tab;
        }
        // Publish a changed strip once, not one WinUI removal/insertion per terminal.
        if (!shownTabs.AsSpan().SequenceEqual(next))
        {
            previousStrip = Connected ? shownTabs : [];
            TerminalTabs.TabItemsSource = shownTabs = next;
        }
        // Only reflect the requested viewer. A refresh (including the selected terminal's exit) never picks one here.
        TerminalTabs.SelectedItem = selected;
        UpdatePaneName();
    }

    // A warm view can be ready before the new strip; a cold grant arrives after it.
    void UpdatePaneName()
    {
        if (viewed is { } pane && TerminalTabs.SelectedItem is TabViewItem { Tag: TabId id } tab &&
            shown.Snapshot.FindPlacement(pane)?.Tab.Id == id)
            AutomationProperties.SetName(PaneHost, AutomationProperties.GetName(tab));
    }

    WorkspaceTransition? FollowExitedTab(MultiplexerSnapshot snapshot, TabHandoff handoff)
    {
        if (selection.Machine is { } machine)
        {
            var (space, pane) = HerdrCoreMultiplexer.ExitBridge.Destination(machine, handoff);
            if (space is { } neighbor) return selection.EnterSpace(snapshot, machine, neighbor);
            if (pane is { } next && snapshot.FindPlacement(next) is { } live && live.Space.Id == selection.Space)
                return selection.FocusPane(snapshot, next);
        }
        if (!handoff.Pending) TrackSelection(null);
        ReleaseSelection();
        return null;
    }

    void TrackSelection(SelectedTabExit? next)
    {
        closeFocus = null;
        selectedExit = next;
        session?.TrackSelection(next);
    }

    // Explicit navigation starts a new selection lifetime. A stream end only releases the viewer;
    // its selection can still hand off when the catalog catches up.
    void SelectTerminal(TerminalSessionId pane, HandoffFocus focus = HandoffFocus.FromSelection, bool renew = false)
    {
        TrackSelection(HerdrCoreMultiplexer.ExitBridge.Create(shown.Directory, pane, selection.Space!.Value));
        RequestViewer(pane, focus, renew);
    }

    void ClearSelection()
    {
        TrackSelection(null);
        RequestViewer(null);
    }

    void CreateSpaceRequested(MachineSpaceGroup group)
    {
        if (!closing && selection.BeginCreateSpace(multiplexer!, shown.Snapshot, group.Machine.Id)) CreationStarted();
    }

    void AddTabClicked(TabView sender, object args)
    {
        if (!closing && SelectedSpace is { } space && selection.BeginCreateTab(multiplexer!, shown.Snapshot, space.Id))
            CreationStarted();
    }

    void CreationStarted()
    {
        DismissCard();
        SyncCreationState();
        Controls();
    }

    void SyncCreationState()
    {
        if (selectedExit != null) selectedExit.CreatingShell = selection.AwaitingCreatedSelection;
    }

    async void TerminalCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs e)
    {
        // The close glyph may belong to an unselected tab. Do not select it or detach a viewer.
        var tab = e.Tab;
        if (updatingSelection || closing || session is not { } gateway || !shown.Snapshot.Capabilities.CanCloseTab ||
            !shownTabs.Contains(tab) || tab.Tag is not TabId id || !closingTabs.Add(id)) return;
        var target = HerdrCoreMultiplexer.TargetOf(id);
        var sessionId = (shown.Snapshot.FindTab(id)!.Layout as PaneNode)?.SessionId;
        string? CurrentLocator() => sessionId is { } pane ? shown.Snapshot.FindSession(pane)?.DisplayLocator : null;
        var locator = CurrentLocator() ?? "this tab";
        tab.IsClosable = false;
        var close = requested == sessionId ? selectedExit : null;
        if (close != null)
        {
            closeFocus = WorkspaceFocus();
            close.BeginKill();
        }
        TabViewItem? CurrentHeader() => shownTabs.FirstOrDefault(item => (TabId)item.Tag == id);
        bool CanShowFeedback() => !closing && session == gateway && CurrentHeader() != null &&
            (close == null || close == selectedExit && requested == sessionId);
        try
        {
            var kill = gateway.KillTerminalAsync(target);
            // The deadline is for feedback, not cancellation: a late acceptance still completes the close.
            try { await kill.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                var waiting = $"Still waiting to close {CurrentLocator() ?? locator}. Check herdr-core on that machine.";
                if (CanShowFeedback()) ShowViewerNotice(waiting);
                try { await kill; }
                finally
                {
                    if (viewerNotice.Text == waiting) viewerNotice = default;
                    if (!closing && Status.Text == waiting) ShowStatus();
                }
            }
            if (closing || session != gateway) return;
            // Keep the tab until the gateway's terminal catalog says the program is gone.
            if (close != null && selectedExit == close)
            {
                close.KillAccepted();
                RefreshSnapshot();
            }
        }
        catch (CoreException ex)
        {
            if (closing || session != gateway) return;
            if (close != null && selectedExit == close)
            {
                RefreshSnapshot(); // Capture a removal already published by the gateway before handling refusal.
                close.KillRefused();
            }
            if (CanShowFeedback())
            {
                ShowViewerNotice($"Could not confirm closing {CurrentLocator() ?? locator}. {ex.Message}");
            }
        }
        finally
        {
            // Acknowledgment need not mean exit. If the program survives, don't strand its close button.
            closingTabs.Remove(id);
            if (!closing && session == gateway && CurrentHeader() is { } header)
                header.IsClosable = shown.Snapshot.Capabilities.CanCloseTab;
        }
    }
}
