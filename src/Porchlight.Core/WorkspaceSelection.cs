using Porchlight.Multiplexer;

namespace Porchlight.Core;

// A null entry leaves the viewer alone. An entry without a pane clears it.
public sealed record WorkspaceEntry(TerminalSessionId? Pane = null, TerminalSessionId? Card = null,
    string? Notice = null, bool Renew = false);

public sealed class WorkspaceSelection(TimeProvider time, Action wake, bool browse) : IDisposable
{
    static readonly TimeSpan LayoutWait = TimeSpan.FromSeconds(3);
    static readonly TimeSpan ExactLaunchWait = TimeSpan.FromSeconds(5);

    sealed class Memory
    {
        public readonly Dictionary<SpaceId, TabId> Tabs = [];
        public readonly Dictionary<TabId, TerminalSessionId> Panes = [];
    }

    // Only the window advances navigation. A timer can invalidate the snapshot, never settle it.
    sealed class Deadline(TimeProvider time, Action wake)
    {
        ITimer? timer;
        long started;
        TimeSpan duration;

        TimeSpan Remaining => duration - time.GetElapsedTime(started);
        public bool Expired => timer != null && Remaining <= TimeSpan.Zero;

        public bool TryArm(TimeSpan timeout)
        {
            if (timer == null)
            {
                duration = timeout;
                started = time.GetTimestamp();
                timer = time.CreateTimer(_ => wake(), null, duration, Timeout.InfiniteTimeSpan);
            }
            else
            {
                // A coarse timer can wake before the timestamp deadline. Keep the same
                // deadline and re-arm the remaining interval, rounding up to a timer tick.
                var remaining = Remaining;
                if (remaining <= TimeSpan.Zero) return false;
                timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
            }
            return true;
        }

        public void Cancel()
        {
            timer?.Dispose();
            timer = null;
        }
    }

    readonly Deadline deadline = new(time, wake);
    readonly Dictionary<MachineId, Memory> memory = [];
    long observed;
    bool startup = true;
    bool browsing = browse;
    SpaceId? suspended;
    public MachineId? Machine { get; private set; }
    public SpaceId? Space { get; private set; }
    public TabId? Tab { get; private set; }
    public TerminalSessionId? Focus { get; private set; }

    public WorkspaceEntry? Refresh(MultiplexerSnapshot snapshot, TerminalSessionId? requested = null)
    {
        if (snapshot.Connection == ConnectionState.Ended) return Enter(snapshot, null, null);
        if (snapshot.Connection != ConnectionState.Connected) return null;
        var since = observed;
        Observe(snapshot);
        var machine = Machine is { } id ? snapshot.FindMachine(id) : null;
        if (Machine != null && (machine == null || machine.AddedRevision > since)) return Enter(snapshot, null, null);
        if (startup) return Start(snapshot, machine);
        if (machine == null) return null;

        bool dropped = machine.DroppedRevision > since;
        if (dropped || machine.State != MachineState.Connected)
        {
            deadline.Cancel();
            suspended ??= Space;
            Space = null;
            Tab = null;
            Focus = null;
            if (machine.State != MachineState.Connected) return dropped ? new() : null;
        }
        if (suspended is { } desired) return Resume(snapshot, machine, desired, dropped);

        // Follow the live viewer, not a previously saved tab, when a late layout moves it.
        if ((requested ?? Focus) is { } pane && snapshot.FindPlacement(pane) is { } live && live.Machine.Id == Machine)
        {
            if (live.Space.Id != Space || live.Tab.Id != Tab || pane != Focus)
                EnterPane(snapshot, live);
            var executor = snapshot.FindMachine(live.Session.ExecutionMachineId)!;
            bool renew = executor.DroppedRevision > since || executor.AddedRevision > since;
            return renew ? new(pane, Renew: true) : null;
        }
        // A surviving split can lose a leaf. A missing tab instead waits for exit handoff.
        if (Tab is { } tab && snapshot.FindTab(tab) is { } surviving && surviving.SpaceId == Space)
            return ChooseTab(snapshot, tab);
        if (Space is { } space && snapshot.FindSpace(space)?.MachineId != Machine) Space = null;
        Tab = null;
        Focus = null;
        return null;
    }

    static SpaceSnapshot? FirstSpace(MachineSnapshot machine) =>
        machine.Spaces.FirstOrDefault(s => !s.Tabs.IsEmpty) ?? machine.Spaces.FirstOrDefault(s => !s.Settling);

    WorkspaceEntry? Resume(MultiplexerSnapshot snapshot, MachineSnapshot machine, SpaceId desired, bool dropped)
    {
        var space = machine.Spaces.FirstOrDefault(s => s.Id == desired);
        bool pending = machine.Settling || space?.Settling == true;
        if (pending && deadline.TryArm(LayoutWait)) return dropped ? new() : null;
        if (space == null || pending && space.Tabs.IsEmpty) space = FirstSpace(machine);
        // A live fallback ends recovery. Without one, wait for a real placement or confirmation.
        if (pending && (space == null || space.Tabs.IsEmpty)) return null;
        var entry = Enter(snapshot, machine.Id, space, browseOnly: browsing);
        return entry with { Renew = dropped };
    }

    WorkspaceEntry? Start(MultiplexerSnapshot snapshot, MachineSnapshot? machine)
    {
        var launch = snapshot.Launch;
        machine ??= launch == null
            ? snapshot.Machines.FirstOrDefault(m => m.IsLocal) ?? snapshot.Machines.FirstOrDefault()
            : launch.Machine is { } pinned ? snapshot.FindMachine(pinned) : null;
        if (machine == null)
            return Enter(snapshot, null, null) with { Notice = launch == null ? null : "The requested machine is not available." };
        if (machine.State != MachineState.Connected) return Enter(snapshot, machine.Id, null);
        Machine = machine.Id;
        var wait = launch?.Exact == true ? ExactLaunchWait : LayoutWait;
        if ((launch?.Settling ?? machine.Settling) && deadline.TryArm(wait)) return null;
        if (launch is { Exact: true })
        {
            if (launch.Session is { } target)
            {
                // An optional layout can still be late when the exact pane is already live.
                if (snapshot.FindPlacement(target) is { } live)
                    return EnterPane(snapshot, live, browsing);
                // The timer and a late origin can arrive in the same repaint.
                if (!deadline.Expired && snapshot.FindBackstage(target) is { } card)
                {
                    var origin = card.OriginSpaceId is { } key ? snapshot.FindSpace(key) : null;
                    return Enter(snapshot, card.OriginMachineId, origin, browseOnly: browsing) with { Card = browsing ? null : target };
                }
            }
            return Enter(snapshot, machine.Id, null) with { Notice = "The requested terminal is not live on this machine." };
        }
        return Enter(snapshot, machine.Id, FirstSpace(machine), browseOnly: browsing);
    }

    void Observe(MultiplexerSnapshot snapshot)
    {
        if (observed == snapshot.Revision) return;
        foreach (var id in memory.Keys)
            if (snapshot.FindMachine(id) is not { } current || current.AddedRevision > observed) memory.Remove(id);
        observed = snapshot.Revision;
    }

    public WorkspaceEntry EnterSpace(MultiplexerSnapshot snapshot, MachineId? machine, SpaceId? space = null)
    {
        var owner = machine is { } id ? snapshot.FindMachine(id) : null;
        var destination = space is { } key ? snapshot.FindSpace(key) : null;
        return Enter(snapshot, owner?.Id, destination?.MachineId == owner?.Id ? destination : null);
    }

    public WorkspaceEntry? ChooseTab(MultiplexerSnapshot snapshot, TabId tab)
    {
        if (snapshot.FindTab(tab) is not { } page) return null;
        var space = snapshot.FindSpace(page.SpaceId)!;
        return Enter(snapshot, space.MachineId, space, page);
    }

    public WorkspaceEntry? FocusPane(MultiplexerSnapshot snapshot, TerminalSessionId pane) =>
        snapshot.FindPlacement(pane) is { } live ? EnterPane(snapshot, live) : null;

    WorkspaceEntry EnterPane(MultiplexerSnapshot snapshot, PanePlacement live, bool browseOnly = false) =>
        Enter(snapshot, live.Machine.Id, live.Space, live.Tab, live.Session.Id, browseOnly);

    static TerminalSessionId FirstPane(LayoutNode layout)
    {
        while (layout is SplitNode split) layout = split.First;
        return ((PaneNode)layout).SessionId;
    }

    WorkspaceEntry Enter(MultiplexerSnapshot snapshot, MachineId? machine, SpaceSnapshot? space,
        TabSnapshot? tab = null, TerminalSessionId? pane = null, bool browseOnly = false)
    {
        Observe(snapshot);
        deadline.Cancel();
        startup = false;
        suspended = null;
        browsing = browseOnly;
        Machine = machine;
        Space = space?.Id;
        Tab = null;
        Focus = null;
        if (browsing || space == null) return new();
        if (!memory.TryGetValue(space.MachineId, out var last)) memory[space.MachineId] = last = new();
        if (space.Tabs.IsEmpty)
        {
            last.Tabs.Remove(space.Id);
            return new();
        }
        if (tab == null && last.Tabs.TryGetValue(space.Id, out var remembered) &&
            snapshot.FindTab(remembered) is { } saved && saved.SpaceId == space.Id) tab = saved;
        tab ??= space.Tabs[0];
        if (pane == null && last.Panes.TryGetValue(tab.Id, out var previous) &&
            snapshot.FindPlacement(previous)?.Tab.Id == tab.Id) pane = previous;
        Tab = last.Tabs[space.Id] = tab.Id;
        Focus = last.Panes[tab.Id] = pane ?? FirstPane(tab.Layout);
        return new(Focus);
    }

    public void CancelStartup()
    {
        if (!startup) return;
        startup = false;
        deadline.Cancel();
    }

    public void Dispose() => deadline.Cancel();
}
