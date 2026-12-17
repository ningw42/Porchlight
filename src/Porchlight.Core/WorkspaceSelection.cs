namespace Porchlight.Core;

// A null entry leaves the current viewer alone. An entry without a Root clears it.
public sealed record WorkspaceEntry(TerminalRef? Root, BackstageTerminal? Card = null, string? Notice = null);

// Owned by one window. The visible space can disappear without losing the user's destination.
public sealed class WorkspaceSelection(TimeProvider time)
{
    readonly Dictionary<(string MachineId, string SpaceId), string> lastTab = [];
    sealed record Startup(TerminalRef? Target, bool Exact, bool Browse);
    Startup? startup;
    bool browsing;
    string? suspendedSpaceId;
    long rosterVersion;
    public Task? LayoutTimeout { get; private set; }
    public Machine? Machine { get; private set; }
    public TerminalSpace? Space { get; private set; }

    public void Start(MachineDirectory catalog, string? machineName, string? address, bool browse)
    {
        var alias = machineName ?? (address == null ? null : LiveTerminal.AliasOf(address));
        Navigate(catalog, catalog.Machines.FirstOrDefault(m => alias == null ? m.IsLocal : m.Name == alias), null);
        startup = new(catalog.ResolveAddress(address), address != null, browse);
    }

    public void CancelStartup()
    {
        if (startup == null) return;
        startup = null;
        LayoutTimeout = null;
    }

    public void Navigate(MachineDirectory catalog, Machine? machine, TerminalSpace? space)
    {
        ObserveRoster(catalog);
        Machine = machine;
        Space = space;
        startup = null;
        LayoutTimeout = null;
        suspendedSpaceId = null;
    }

    public void Remember(TerminalSpace space, TerminalRef target)
    {
        browsing = false;
        lastTab[(target.MachineId, space.Id)] = target.LocalId;
    }

    public WorkspaceEntry Enter(MachineDirectory catalog, Machine? machine, TerminalSpace? space, bool browse = false)
    {
        Navigate(catalog, machine, space);
        browsing = browse;
        if (browse || machine == null || space == null) return new(null);
        var target = PreferredRoot(catalog, machine, space);
        if (target == null) lastTab.Remove((machine.Id, space.Id));
        else Remember(space, target);
        return new(target);
    }

    TerminalRef? PreferredRoot(MachineDirectory catalog, Machine machine, TerminalSpace space)
    {
        var tabs = catalog.TerminalsIn(machine, space);
        var remembered = lastTab.GetValueOrDefault((machine.Id, space.Id));
        return (tabs.FirstOrDefault(t => t.Target.LocalId == remembered) ?? tabs.FirstOrDefault())?.Target;
    }

    void ObserveRoster(MachineDirectory catalog)
    {
        if (rosterVersion == catalog.RosterVersion) return;
        foreach (var key in lastTab.Keys)
            if (catalog.FindMachine(key.MachineId) == null || catalog.LastTransition(key.MachineId).Added > rosterVersion)
                lastTab.Remove(key);
        rosterVersion = catalog.RosterVersion;
    }

    public WorkspaceEntry? Refresh(MachineDirectory catalog, TerminalRef? requested = null)
    {
        var since = rosterVersion;
        ObserveRoster(catalog);
        if (Machine == null)
        {
            if (startup == null) return null;
            CancelStartup();
            return new(null, Notice: "The requested machine is not available.");
        }
        var previous = Machine;
        var changes = catalog.LastTransition(previous.Id);
        Machine = catalog.FindMachine(previous.Id);
        if (Machine == null || changes.Added > since) return Enter(catalog, null, null);
        if (startup != null) return FinishStartup(catalog, Machine, startup);
        bool dropped = changes.Dropped > since;
        if (!Machine.Available || dropped)
        {
            suspendedSpaceId ??= Space?.Id;
            LayoutTimeout = null;
            Space = null;
            if (!Machine.Available) return previous.Available ? new(null) : null;
        }
        var desired = suspendedSpaceId ?? Space?.Id;
        var space = catalog.SpacesFor(Machine).FirstOrDefault(s => s.Id == desired);
        if (suspendedSpaceId != null)
            return Resume(catalog, Machine, space, requested, dropped);

        // While connected, follow placement changes without replacing the viewer.
        if (requested?.MachineId == Machine.Id && catalog.LocateRoot(requested).Space is { } live)
        {
            space = live;
            Remember(live, requested);
        }
        Space = space;
        return null;
    }

    WorkspaceEntry? Resume(MachineDirectory catalog, Machine machine, TerminalSpace? desired, TerminalRef? requested, bool dropped)
    {
        // The layout can arrive before terminal.get confirms the last saved Root is gone.
        bool pruning = desired != null && catalog.PendingPrunes.Contains((machine.Id, desired.Id));
        if (catalog.AwaitingLayout(machine) || pruning)
        {
            if (WaitingForLayout()) return dropped ? new(null) : null;
            // Offer a live fallback without committing it as the user's choice. Navigation
            // cancels recovery, but a late reply can still restore a saved-only Root.
            if (Space != null) return null;
            var fallback = (pruning ? null : desired) ?? catalog.StartupSpace(machine, null);
            if (fallback == null || PreferredRoot(catalog, machine, fallback) is not { } root) return null;
            Space = fallback;
            return new(browsing ? null : root);
        }
        var entry = Enter(catalog, machine, desired ?? catalog.StartupSpace(machine, null), browsing);
        return !dropped && entry.Root == requested ? null : entry;
    }

    WorkspaceEntry? FinishStartup(MachineDirectory catalog, Machine machine, Startup launch)
    {
        var target = launch.Target;
        bool missing = launch.Exact && target?.MachineId != machine.Id;
        if (!missing && catalog.AwaitingLayout(machine, target) && WaitingForLayout()) return null;
        if (!missing && catalog.Backstage.FirstOrDefault(t => t.Target == target) is { } child)
            return Enter(catalog, child.Origin, child.Space, launch.Browse) with { Card = launch.Browse ? null : child };
        var start = missing ? null : catalog.StartupSpace(machine, target);
        if (!launch.Browse && start != null && target != null) Remember(start, target);
        var entry = Enter(catalog, machine, start, launch.Browse);
        return machine.Available && launch.Exact && start == null
            ? entry with { Notice = "The requested terminal is not live on this machine." } : entry;
    }

    bool WaitingForLayout()
    {
        // Optional doc.get must not hide live labelled Roots indefinitely.
        LayoutTimeout ??= Task.Delay(TimeSpan.FromSeconds(startup?.Exact == true ? 5 : 3), time);
        return !LayoutTimeout.IsCompleted;
    }
}
