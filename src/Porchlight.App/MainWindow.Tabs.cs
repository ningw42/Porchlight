using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    // Reuse headers from at most one displaced strip; never cache a space's membership.
    TabViewItem[] shownTabs = [], previousStrip = [];
    SelectedTabExit? selectedExit;
    object? closeFocus;

    bool CloseHasFocus => closeFocus != null && WorkspaceFocus() == closeFocus;

    TabHandoff? ReconcileExit(MachineDirectory catalog)
    {
        var handoff = selectedExit?.Reconcile(catalog, stripDirectory);
        if (card != null && handoff != null) return handoff with { Focus = HandoffFocus.None };
        // A delayed × must not adopt a control the user focused while waiting for the kill or prune.
        if (handoff?.Focus != HandoffFocus.FromSelection) return handoff;
        var current = WorkspaceFocus();
        return current == null || current == closeFocus || current == releasedPaneFocus ||
            ReferenceEquals(current, viewerHost?.Host) || current == TerminalTabs.SelectedItem
            ? handoff : handoff with { Focus = HandoffFocus.None };
    }

    string AutomationKey(TerminalRef target) => target.MachineId == session?.Identity.Id
        ? target.LocalId : $"{target.MachineId}/{target.LocalId}";

    // Keep the native tab (and keyboard focus) when only the foreground title changes.
    // Neither a display name nor a position in the strip identifies a terminal.
    void ShowTerminalTabs(IReadOnlyList<LiveTerminal> terminals)
    {
        if (session == null) previousStrip = [];
        var existing = shownTabs.ToDictionary(tab => (TerminalRef)tab.Tag);
        foreach (var tab in previousStrip) existing.TryAdd((TerminalRef)tab.Tag, tab);
        var next = new TabViewItem[terminals.Count];
        TabViewItem? selected = null;
        for (int i = 0; i < terminals.Count; ++i)
        {
            var terminal = terminals[i];
            var target = terminal.Target;
            if (!existing.TryGetValue(target, out var tab))
            {
                tab = new TabViewItem { Tag = target, IsClosable = session?.SupportsKill == true, MaxWidth = 240 };
                tab.Tapped += (_, _) => DismissCard();
                AutomationProperties.SetAutomationId(tab, $"TerminalTab-{AutomationKey(target)}");
            }
            next[i] = tab;
            if (!Equals(tab.Header, terminal.Title)) tab.Header = terminal.Title;
            if (AutomationProperties.GetName(tab) != terminal.Label)
            {
                AutomationProperties.SetName(tab, terminal.Label);
                ToolTipService.SetToolTip(tab, terminal.Label);
            }
            if (target == requested) selected = tab;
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
        if (TerminalTabs.SelectedItem is TabViewItem { Tag: TerminalRef target } tab && target == viewed)
            AutomationProperties.SetName(PaneHost, AutomationProperties.GetName(tab));
    }

    void FollowExitedTab(TabHandoff handoff)
    {
        if (handoff.Neighbor is { } next && selectedMachineId == next.MachineId && selectedSpace is { } space)
        {
            viewerNotice = null;
            spaceTabs.Remember(space, next);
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
        if (selectedMachineId != null && selectedSpace != null) _ = CreateShell(selectedMachineId, selectedSpace.Id);
    }

    async Task CreateShell(string machineId, string? spaceId)
    {
        if (closing || createIntent.HasValue || session is not { SupportsCreate: true } gateway || !gateway.Directory.IsAvailable(machineId)) return;
        DismissCard();
        var intent = ++selectionIntent;
        createIntent = intent;
        var origin = selectedExit;
        if (origin != null) origin.CreatingShell = true;
        startupPending = false;
        Controls();
        try
        {
            var launch = gateway.CreateShellAsync(machineId, spaceId, requested);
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
            var catalog = gateway.Directory;
            if (catalog.LocateRoot(created.Target) is not ({ } machine, { } space) || space.Id != created.Space.Id) return;
            viewerNotice = null;
            spaceTabs.Remember(space, created.Target);
            if (spaceId == null) ExpandMachine(machine);
            ShowScope(catalog, machine, space, enterSpace: true);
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
        if (updatingSelection || closing || !tab.IsClosable || !shownTabs.Contains(tab) || tab.Tag is not TerminalRef target ||
            session is not { SupportsKill: true } gateway || selectedMachineId != target.MachineId || selectedSpace == null) return;
        tab.IsClosable = false;
        var close = requested == target ? selectedExit : null;
        if (close != null)
        {
            closeFocus = WorkspaceFocus();
            close.BeginKill();
        }
        string Caption() => stripDirectory.Terminals.FirstOrDefault(t => t.Target == target)?.Address ?? target.LocalId;
        bool CanShowFeedback() => !closing && session == gateway && shownTabs.Contains(tab) &&
            (close == null || close == selectedExit && requested == target);
        try
        {
            var kill = gateway.KillTerminalAsync(target);
            // The deadline is for feedback, not cancellation: a late acceptance still completes the close.
            try { await kill.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                var waiting = $"Still waiting to close {Caption()}. Check herdr-core on that machine.";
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
                viewerNotice = $"Could not confirm closing {Caption()}. {ex.Message}";
                ShowStatus(viewerNotice);
            }
        }
        finally
        {
            // Acknowledgment need not mean exit. If the program survives, don't strand its close button.
            if (!closing && session == gateway) tab.IsClosable = true;
        }
    }
}
