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
        if (session == null) previousStrip = [];
        var existing = shownTabs.ToDictionary(tab => (TabId)tab.Tag);
        foreach (var tab in previousStrip) existing.TryAdd((TabId)tab.Tag, tab);
        var next = new TabViewItem[tabs.Count];
        var selectedId = RequestedSession is { } id ? shown.Snapshot.FindPlacement(id)?.Tab.Id : null;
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
            previousStrip = session != null ? shownTabs : [];
            TerminalTabs.TabItemsSource = shownTabs = next;
        }
        // Only reflect the requested viewer. A refresh (including the selected terminal's exit) never picks one here.
        TerminalTabs.SelectedItem = selected;
        UpdatePaneName();
    }

    // A warm view can be ready before the new strip; a cold grant arrives after it.
    void UpdatePaneName()
    {
        if (viewed != null && TerminalTabs.SelectedItem is TabViewItem { Tag: TabId id } tab &&
            shown.Snapshot.FindPlacement(HerdrCoreMultiplexer.SessionIdOf(viewed))?.Tab.Id == id)
            AutomationProperties.SetName(PaneHost, AutomationProperties.GetName(tab));
    }

    void FollowExitedTab(MachineDirectory catalog, TabHandoff handoff)
    {
        if (handoff.Neighbor is { } next && selection.Machine?.Id == next.MachineId && selection.Space is { } space)
        {
            viewerNotice = null;
            selection.Enter(catalog, selection.Machine, space, next);
            SelectTerminal(next, space.Id, handoff.Focus);
        }
        else
        {
            if (!handoff.Pending) TrackSelection(null);
            ReleaseSelection();
        }
    }

    void TrackSelection(SelectedTabExit? next)
    {
        closeFocus = null;
        selectedExit = next;
        session?.TrackSelection(next);
    }

    // Explicit navigation starts a new selection lifetime. A stream end only releases the viewer;
    // its selection can still hand off when the catalog catches up.
    void SelectTerminal(TerminalRef target, string spaceId, HandoffFocus focus = HandoffFocus.FromSelection)
    {
        TrackSelection(new(target, spaceId));
        RequestViewer(target, focus);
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
            shown.Snapshot.FindMachine(machineId)?.State != MachineState.Connected ||
            HerdrCoreMultiplexer.FindMachine(shown.Directory, machineId) is not { } route) return;
        var destination = spaceId is { } id ? HerdrCoreMultiplexer.FindSpace(shown.Directory, id) : null;
        if (spaceId != null && destination == null) return;
        DismissCard();
        var intent = ++selectionIntent;
        createIntent = intent;
        var origin = selectedExit;
        if (origin != null) origin.CreatingShell = true;
        selection.CancelStartup();
        Controls();
        try
        {
            var launch = gateway.CreateShellAsync(route.Id, destination?.Id, requested);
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
            var next = multiplexer!.ReadCatalog();
            if (next.Directory.LocateRoot(created.Target) is not ({ } machine, { } space) || space.Id != created.Space.Id) return;
            if (spaceId == null) ExpandMachine(machineId);
            ShowScope(next, selection.Enter(next.Directory, machine, space, created.Target));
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
        if (updatingSelection || closing || !tab.IsClosable || !shownTabs.Contains(tab) || tab.Tag is not TabId id ||
            session is not { } gateway || !shown.Snapshot.Capabilities.CanCloseTab || SelectedSpace is not { } space ||
            shown.Snapshot.FindTab(id)?.SpaceId != space.Id || !closingTabs.Add(id)) return;
        var target = HerdrCoreMultiplexer.TargetOf(id);
        var sessionId = HerdrCoreMultiplexer.SessionIdOf(target);
        var locator = shown.Snapshot.FindSession(sessionId)?.DisplayLocator;
        string? DisplayLocator() => shown.Snapshot.FindSession(sessionId)?.DisplayLocator ?? locator;
        tab.IsClosable = false;
        var close = requested == target ? selectedExit : null;
        if (close != null)
        {
            closeFocus = WorkspaceFocus();
            close.BeginKill();
        }
        TabViewItem? CurrentHeader() => shownTabs.FirstOrDefault(item => (TabId)item.Tag == id);
        bool CanShowFeedback() => !closing && session == gateway && CurrentHeader() != null &&
            (close == null || close == selectedExit && requested == target);
        try
        {
            var kill = gateway.KillTerminalAsync(target);
            // The deadline is for feedback, not cancellation: a late acceptance still completes the close.
            try { await kill.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                var waiting = $"Still waiting to close {DisplayLocator()}. Check herdr-core on that machine.";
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
                RefreshList(gateway);
            }
        }
        catch (CoreException ex)
        {
            if (closing || session != gateway) return;
            if (close != null && selectedExit == close)
            {
                RefreshList(gateway); // Capture a removal already published by the gateway before handling refusal.
                close.KillRefused();
            }
            if (CanShowFeedback())
            {
                viewerNotice = $"Could not confirm closing {DisplayLocator()}. {ex.Message}";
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
