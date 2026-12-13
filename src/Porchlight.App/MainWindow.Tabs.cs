using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    // Reuse headers from at most one displaced strip; never cache a space's membership or a viewer.
    TabViewItem[] shownTabs = [], previousStrip = [];
    // The attached tab whose × was clicked, in the space it was closed from. Any selection
    // change cancels it (see SelectTerminal); its own stream ending does not. A retry reuses it.
    sealed class ClosingTab(TerminalRef target, string? spaceId, long intent)
    {
        public readonly TerminalRef Target = target;
        public readonly string? SpaceId = spaceId;
        // A create click after × advances selectionIntent before its shell commits: then only revoke.
        public readonly long Intent = intent;
        public bool Accepted; // The core answered terminal.kill without an error, however late.
        public int? Slot;     // Its strip index when the catalog dropped it; later strips no longer show it.
    }
    ClosingTab? closingSelected;

    // Keep the native tab (and keyboard focus) when only the foreground title changes.
    // Neither a display name nor a position in the strip identifies a terminal.
    void ShowTerminalTabs(HerdMachine? machine, IReadOnlyList<LiveTerminal> terminals)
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

    // A close is confirmed once the core accepts the kill and the catalog drops the terminal, in
    // either order. Then show the tab now in its slot, or the last tab, but only in the space it
    // was closed from; otherwise just revoke its viewer. Runs before the strip is replaced.
    void FollowClosedTab(MachineDirectory catalog, IReadOnlyList<LiveTerminal> items)
    {
        if (closingSelected is not { } close || catalog.Terminals.Any(t => t.Address == close.Target.Address)) return;
        close.Slot ??= Array.FindIndex(shownTabs, tab => Equals(tab.Tag, close.Target));
        if (!close.Accepted) return;
        closingSelected = null;
        var next = close.Slot >= 0 && items.Count > 0 ? items[Math.Min(close.Slot.Value, items.Count - 1)] : null;
        if (next != null && close.Intent == selectionIntent && next.Space.Id == close.SpaceId &&
            selectedMachine is { } machine && machine.Id == close.Target.MachineId)
        {
            viewerNotice = null;
            spaceTabs.Remember(machine, next.Space, next.Address);
            SelectTerminal(new(machine.Id, next.Address));
        }
        else if (requested == close.Target) SelectTerminal(null);
    }

    // Every selection change, by the user or on their behalf, cancels a pending close. Stream ends
    // and failed mounts call RequestViewer directly: they release a viewer but select nothing.
    void SelectTerminal(TerminalRef? target)
    {
        closingSelected = null;
        RequestViewer(target);
    }

    void CreateSpaceRequested(MachineSpaceGroup group) => _ = CreateShell(group.Machine, null);

    void AddTabClicked(TabView sender, object args)
    {
        if (selectedMachine != null && selectedSpace != null) _ = CreateShell(selectedMachine, selectedSpace);
    }

    async Task CreateShell(HerdMachine machine, TerminalSpace? space)
    {
        if (closing || creating || !machine.Available || session is not { SupportsCreate: true } gateway) return;
        creating = true;
        var intent = ++selectionIntent;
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
            if (space == null) MachineGroups.Children.Cast<MachineSpaceGroup>().FirstOrDefault(g => g.Machine.Id == machine.Id)?.Expand();
            ShowScope(catalog, machine, terminal.Space, enterSpace: true);
        }
        catch (CoreException ex)
        {
            if (!closing && session == gateway && intent == selectionIntent) ShowStatus(viewerNotice = ex.Message);
        }
        finally
        {
            creating = false;
            if (!closing) Controls();
        }
    }

    async void TerminalCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs e)
    {
        // The close glyph may belong to an unselected tab. Do not select it or detach a viewer.
        var tab = e.Tab;
        if (updatingSelection || closing || !tab.IsClosable || !shownTabs.Contains(tab) || tab.Tag is not TerminalRef target ||
            session is not { SupportsKill: true } gateway || selectedMachine?.Id != target.MachineId || selectedSpace is not { } space) return;
        tab.IsClosable = false;
        // Only a close of this attached tab can be pending here; any other selection would have cancelled it.
        var close = requested == target ? closingSelected ??= new(target, space.Id, selectionIntent) : null;
        try
        {
            var kill = gateway.KillTerminalAsync(target.Address, target.MachineId);
            // The deadline is for feedback, not cancellation: a late acceptance still completes the close.
            try { await kill.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                var waiting = $"Still waiting to close {target.Address}. Check the machine in HerdR.";
                if (!closing && session == gateway && shownTabs.Contains(tab)) ShowStatus(viewerNotice = waiting);
                try { await kill; }
                finally
                {
                    if (viewerNotice == waiting) viewerNotice = null;
                    if (!closing && Status.Text == waiting) ShowStatus();
                }
            }
            if (closing || session != gateway) return;
            // Keep the tab until the gateway's terminal catalog says the program is gone.
            if (close != null && closingSelected == close)
            {
                close.Accepted = true;
                RefreshList(gateway);
            }
        }
        catch (CoreException ex)
        {
            // Refusing a retry doesn't undo an earlier acceptance; that close still waits for the catalog.
            if (close is { Accepted: false } && closingSelected == close) closingSelected = null;
            if (closing || session != gateway) return;
            if (shownTabs.Contains(tab))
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
