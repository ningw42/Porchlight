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
        if (shown.Snapshot.Connection != ConnectionState.Connected) previousStrip = [];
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
                tab.Tapped += (_, _) => DismissCard();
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
            previousStrip = shown.Snapshot.Connection == ConnectionState.Connected ? shownTabs : [];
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

    WorkspaceEntry? FollowExitedTab(MultiplexerSnapshot snapshot, TabHandoff handoff)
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

    void CreateSpaceRequested(MachineSpaceGroup group) => _ = CreateShell(group.Machine.Id, null);

    void AddTabClicked(TabView sender, object args)
    {
        if (SelectedSpace is { } space) _ = CreateShell(space.MachineId, space.Id);
    }

    async Task CreateShell(MachineId machineId, SpaceId? spaceId)
    {
        var capabilities = shown.Snapshot.Capabilities;
        if (closing || createIntent.HasValue || session is not { } gateway ||
            !(spaceId == null ? capabilities.CanCreateSpace : capabilities.CanCreateTab) ||
            shown.Snapshot.FindMachine(machineId)?.State != MachineState.Connected) return;
        var route = HerdrCoreMultiplexer.FindMachine(shown.Directory, machineId)!;
        var destination = spaceId is { } id ? HerdrCoreMultiplexer.FindSpace(shown.Directory, id)!.Id : null;
        DismissCard();
        var intent = ++selectionIntent;
        createIntent = intent;
        var origin = selectedExit;
        if (origin != null) origin.CreatingShell = true;
        selection.CancelStartup();
        Controls();
        try
        {
            var launch = gateway.CreateShellAsync(route.Id, destination,
                requested is { } current ? HerdrCoreMultiplexer.TargetOf(current) : null);
            // The deadline is for feedback, not cancellation: either half of the confirmation can be late.
            LiveTerminal created;
            try { created = await launch.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                if (!closing && session == gateway && intent == selectionIntent)
                    ShowStatus(viewerNotice = "Still waiting for the new shell. Check the machine before trying again.");
                created = await launch;
            }
            if (closing || session != gateway || intent != selectionIntent) return;
            var next = readCatalog();
            var pane = HerdrCoreMultiplexer.SessionIdOf(created.Target);
            if (next.Snapshot.FindPlacement(pane) is not { } live || live.Machine.Id != machineId ||
                HerdrCoreMultiplexer.FindSpace(next.Directory, live.Space.Id)?.Id != created.Space.Id) return;
            if (spaceId == null) ExpandMachine(machineId);
            ShowScope(next, selection.FocusPane(next.Snapshot, pane));
        }
        catch (CoreException ex)
        {
            if (!closing && session == gateway && intent == selectionIntent) ShowStatus(viewerNotice = ex.Message);
        }
        finally
        {
            createIntent = null;
            if (origin != null) origin.CreatingShell = false;
            if (!closing) Controls();
        }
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
                if (CanShowFeedback()) ShowStatus(viewerNotice = waiting);
                try { await kill; }
                finally
                {
                    if (viewerNotice == waiting) viewerNotice = null;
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
                viewerNotice = $"Could not confirm closing {CurrentLocator() ?? locator}. {ex.Message}";
                ShowStatus(viewerNotice);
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
