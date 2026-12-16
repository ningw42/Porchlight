using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    // Reuse headers from at most one displaced strip; never cache a space's membership or a viewer.
    TabViewItem[] shownTabs = [], previousStrip = [];
    SelectedTabExit? selectedExit;
    object? closeFocus;

    bool CloseHasFocus => closeFocus != null && viewerHost.SafeFocusMarker() == closeFocus;

    TabHandoff? ReconcileExit(MachineDirectory catalog)
    {
        var handoff = selectedExit?.Reconcile(catalog, stripDirectory);
        if (card != null && handoff != null) return handoff with { Focus = HandoffFocus.None };
        // A delayed × must not adopt a control the user focused while waiting for the kill or prune.
        if (handoff?.Focus != HandoffFocus.FromSelection) return handoff;
        var current = viewerHost.SafeFocusMarker();
        return current == null || current == closeFocus || current == releasedPaneFocus ||
            ReferenceEquals(current, PaneHost) || current == TerminalTabs.SelectedItem
            ? handoff : handoff with { Focus = HandoffFocus.None };
    }

    // Keep the native tab (and keyboard focus) when only the foreground title changes.
    // Neither a display name nor a position in the strip identifies a terminal.
    void ShowTerminalTabs(Machine? machine, IReadOnlyList<LiveTerminal> terminals)
    {
        if (session == null) previousStrip = [];
        var existing = shownTabs.ToDictionary(tab => (TerminalRef)tab.Tag);
        foreach (var tab in previousStrip) existing.TryAdd((TerminalRef)tab.Tag, tab);
        var next = new TabViewItem[terminals.Count];
        TabViewItem? selected = null;
        for (int i = 0; i < terminals.Count; ++i)
        {
            var terminal = terminals[i];
            var target = new TerminalRef(machine!.Id, terminal.Address);
            if (!existing.TryGetValue(target, out var tab))
            {
                tab = new TabViewItem { Tag = target, IsClosable = session?.SupportsKill == true, MaxWidth = 240 };
                tab.Tapped += (_, _) => DismissCard();
                AutomationProperties.SetAutomationId(tab, $"TerminalTab-{terminal.Address}");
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
        if (selected != null && !string.IsNullOrEmpty(AutomationProperties.GetName(PaneHost)))
            AutomationProperties.SetName(PaneHost, AutomationProperties.GetName(selected));
    }

    void FollowExitedTab(TabHandoff handoff)
    {
        if (handoff.Neighbor is { } next && selectedMachine is { } machine && selectedSpace is { } space)
        {
            viewerNotice = null;
            spaceTabs.Remember(machine, space, next.Address);
            SelectTerminal(next, space.Id, handoff.Focus);
        }
        else
        {
            if (!handoff.Pending) TrackSelection(null);
            if (requested == null) return;
            var retiring = viewerHost.Mounted;
            bool focused = mainActive && retiring != null && FocusedViewer() == retiring;
            RequestViewer(null);
            if (retiring != null) _ = FinishRetiredPane(retiring, revision, selectionIntent, focused);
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

    void CreateSpaceRequested(MachineSpaceGroup group) => _ = CreateShell(group.Machine, null);

    void AddTabClicked(TabView sender, object args)
    {
        if (selectedMachine != null && selectedSpace != null) _ = CreateShell(selectedMachine, selectedSpace);
    }

    async Task CreateShell(Machine machine, TerminalSpace? space)
    {
        if (closing || createIntent.HasValue || !machine.Available || session is not { SupportsCreate: true } gateway) return;
        DismissCard();
        var intent = ++selectionIntent;
        createIntent = intent;
        var origin = selectedExit;
        if (origin != null) origin.CreatingShell = true;
        startupPending = false;
        Controls();
        try
        {
            var source = requested?.MachineId == machine.Id ? requested.Address : null;
            var launch = gateway.CreateShellAsync(machine, space, source);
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
            if (!catalog.Machines.Contains(machine) || catalog.Terminals.FirstOrDefault(t => t.Address == created.Address) is not { } terminal ||
                terminal.Space.Id != created.Space.Id) return;
            viewerNotice = null;
            spaceTabs.Remember(machine, terminal.Space, terminal.Address);
            if (space == null) ExpandMachine(machine);
            ShowScope(catalog, machine, terminal.Space, enterSpace: true);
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
            session is not { SupportsKill: true } gateway || selectedMachine?.Id != target.MachineId || selectedSpace == null) return;
        tab.IsClosable = false;
        var close = requested == target ? selectedExit : null;
        if (close != null)
        {
            closeFocus = viewerHost.SafeFocusMarker();
            close.BeginKill();
        }
        bool CanShowFeedback() => !closing && session == gateway && shownTabs.Contains(tab) &&
            (close == null || close == selectedExit && requested == target);
        try
        {
            var kill = gateway.KillTerminalAsync(target.Address, target.MachineId);
            // The deadline is for feedback, not cancellation: a late acceptance still completes the close.
            try { await kill.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                var waiting = $"Still waiting to close {target.Address}. Check the machine in HerdR.";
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
                viewerNotice = $"Could not confirm closing {target.Address}. {ex.Message}";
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
