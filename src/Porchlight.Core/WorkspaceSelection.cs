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
    string? desiredSpaceId;
    public Task? LayoutTimeout { get; private set; }
    public Machine? Machine { get; private set; }
    public TerminalSpace? Space { get; private set; }

    public void Start(MachineDirectory catalog, string? machineName, string? address, bool browse)
    {
        var alias = machineName ?? (address == null ? null : LiveTerminal.AliasOf(address));
        Navigate(catalog.Machines.FirstOrDefault(m => alias == null ? m.IsLocal : m.Name == alias), null);
        startup = new(catalog.ResolveAddress(address), address != null, browse);
    }

    public void CancelPending()
    {
        startup = null;
        LayoutTimeout = null;
        desiredSpaceId = Space?.Id;
    }

    public void Navigate(Machine? machine, TerminalSpace? space)
    {
        Machine = machine;
        Space = space;
        CancelPending();
    }

    public void Remember(TerminalSpace space, TerminalRef target)
    {
        browsing = false;
        lastTab[(target.MachineId, space.Id)] = target.LocalId;
    }

    public WorkspaceEntry Enter(MachineDirectory catalog, Machine? machine, TerminalSpace? space, bool browse = false)
    {
        Navigate(machine, space);
        browsing = browse;
        if (browse || machine == null || space == null) return new(null);
        var tabs = catalog.TerminalsIn(machine, space);
        var key = (machine.Id, space.Id);
        if (tabs.Count == 0) { lastTab.Remove(key); return new(null); }
        var remembered = lastTab.GetValueOrDefault(key);
        var target = (tabs.FirstOrDefault(t => t.Target.LocalId == remembered) ?? tabs[0]).Target;
        Remember(space, target);
        return new(target);
    }

    public WorkspaceEntry? Refresh(MachineDirectory catalog, TerminalRef? requested = null)
    {
        foreach (var key in lastTab.Keys)
            if (catalog.FindMachine(key.MachineId) == null) lastTab.Remove(key);
        var previous = Machine;
        if (previous != null) Machine = catalog.FindMachine(previous.Id);
        if (startup != null) return FinishStartup(catalog, startup);
        if (previous == null) return null;
        if (Machine == null) return Enter(catalog, null, null);
        if (!Machine.Available)
        {
            LayoutTimeout = null;
            Space = null;
            return previous.Available ? new(null) : null;
        }
        if (Space == null && desiredSpaceId != null)
        {
            // The layout can arrive before terminal.get confirms the last saved Root is gone.
            bool pruning = catalog.PendingPrunes.Contains((Machine.Id, desiredSpaceId));
            bool awaiting = catalog.AwaitingLayout(Machine);
            if ((awaiting || pruning) && WaitingForLayout()) return null;
            var desired = pruning ? null : catalog.SpacesFor(Machine).FirstOrDefault(s => s.Id == desiredSpaceId);
            var destination = desired ?? catalog.StartupSpace(Machine, null);
            if (awaiting && destination == null) return null;
            return Enter(catalog, Machine, destination, browsing);
        }
        // A late placement may move the requested Root, never replace it with another viewer.
        var live = requested?.MachineId == Machine.Id ? catalog.LocateRoot(requested).Space : null;
        Space = live ?? catalog.SpacesFor(Machine).FirstOrDefault(s => s.Id == desiredSpaceId);
        desiredSpaceId = Space?.Id;
        if (live != null) Remember(live, requested!);
        return null;
    }

    WorkspaceEntry? FinishStartup(MachineDirectory catalog, Startup launch)
    {
        if (Machine == null)
        {
            CancelPending();
            return new(null, Notice: "The requested machine is not available.");
        }
        var target = launch.Target;
        bool missing = launch.Exact && target?.MachineId != Machine.Id;
        if (!missing && catalog.AwaitingLayout(Machine, target) && WaitingForLayout()) return null;
        if (!missing && catalog.Backstage.FirstOrDefault(t => t.Target == target) is { } child)
            return Enter(catalog, child.Origin, child.Space, launch.Browse) with { Card = launch.Browse ? null : child };
        var start = missing ? null : catalog.StartupSpace(Machine, target);
        if (!launch.Browse && start != null && target != null) Remember(start, target);
        var entry = Enter(catalog, Machine, start, launch.Browse);
        return Machine.Available && launch.Exact && start == null
            ? entry with { Notice = "The requested terminal is not live on this machine." } : entry;
    }

    bool WaitingForLayout()
    {
        // Optional doc.get must not hide live labelled Roots indefinitely.
        LayoutTimeout ??= Task.Delay(TimeSpan.FromSeconds(startup?.Exact == true ? 5 : 3), time);
        return !LayoutTimeout.IsCompleted;
    }
}
