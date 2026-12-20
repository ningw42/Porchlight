using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed class WorkspaceSelection : IDisposable
{
    public const string CreationSlowNotice = "Still waiting for the new shell. Check the machine before trying again.";
    static readonly TimeSpan CreationWait = TimeSpan.FromSeconds(10);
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

    readonly Deadline settlingDeadline, creationFeedbackDeadline;
    readonly Action wake;
    volatile bool disposed;

    public WorkspaceSelection(TimeProvider time, Action wake, bool browse)
    {
        this.wake = wake;
        browsing = browse;
        settlingDeadline = new(time, Wake);
        creationFeedbackDeadline = new(time, Wake);
    }

    void Wake()
    {
        if (!disposed) wake();
    }

    string? creationNotice;
    bool slowNotice;
    readonly Dictionary<MachineId, Memory> memory = [];
    long observed;
    bool startup = true;
    bool browsing;
    SpaceId? suspended;
    public MachineId? Machine { get; private set; }
    public SpaceId? Space { get; private set; }
    public TabId? Tab { get; private set; }
    public TerminalSessionId? Focus { get; private set; }

    sealed record Creation(MachineId? Machine, SpaceId? Space)
    {
        public Task<CreateResult>? Launch;
        public long PublishedRevision = long.MaxValue;
    }
    Creation? creation;
    public bool IsCreating => creation != null;
    public bool AwaitingCreatedSelection { get; private set; }
    public long NavigationGeneration { get; private set; }

    bool CanCreateOn(MultiplexerSnapshot snapshot, MachineId machine) =>
        !disposed && !IsCreating && snapshot.Connection == ConnectionState.Connected && snapshot.FindMachine(machine)?.State == MachineState.Connected;

    public bool CanCreateSpace(MultiplexerSnapshot snapshot, MachineId machine) =>
        snapshot.Capabilities.CanCreateSpace && CanCreateOn(snapshot, machine);

    public bool CanCreateTab(MultiplexerSnapshot snapshot, SpaceId space) =>
        snapshot.Capabilities.CanCreateTab && snapshot.FindSpace(space) is { } target && CanCreateOn(snapshot, target.MachineId);

    public bool BeginCreateSpace(IMultiplexer mux, MultiplexerSnapshot snapshot, MachineId machine) =>
        CanCreateSpace(snapshot, machine) && Begin(mux, new(machine, null));

    public bool BeginCreateTab(IMultiplexer mux, MultiplexerSnapshot snapshot, SpaceId space) =>
        CanCreateTab(snapshot, space) && Begin(mux, new(null, space));

    bool Begin(IMultiplexer mux, Creation pending)
    {
        CancelStartup();
        NavigationGeneration++;
        creation = pending;
        AwaitingCreatedSelection = true;
        pending.Launch = pending.Machine is { } machine ? mux.CreateSpaceAsync(machine, Focus)
            : mux.CreateTabAsync(pending.Space!.Value, Focus);
        if (!pending.Launch.IsCompleted) creationFeedbackDeadline.TryArm(CreationWait);
        _ = WakeOnCompletion(mux, pending);
        return true;
    }

    async Task WakeOnCompletion(IMultiplexer mux, Creation pending)
    {
        await pending.Launch!.ConfigureAwait(false);
        // Completion can overtake an already pulled snapshot. Stamp only a revision,
        // not a second catalog to render. The queued pull will see at least this one.
        Volatile.Write(ref pending.PublishedRevision, mux.CurrentSnapshot.Revision);
        Wake();
    }

    public WorkspaceTransition Refresh(MultiplexerSnapshot snapshot, TerminalSessionId? requested = null)
    {
        if (snapshot.Connection == ConnectionState.Ended)
        {
            creation = null;
            DisarmCreation();
            return Enter(snapshot, null, null);
        }
        if (snapshot.Connection != ConnectionState.Connected) return WorkspaceTransition.Keep();
        var change = Reconcile(snapshot, requested);
        if (!slowNotice && change.Notice is not NoticeTransition.Keep) creationNotice = null;
        if (creation is not { Launch: not null } pending) return change;
        // An automatic viewer change must not dismiss a launch notice we already emitted.
        if (slowNotice && change.Notice is NoticeTransition.Clear)
            change = new(change.Viewer, new NoticeTransition.Keep());
        if (!pending.Launch.IsCompleted)
        {
            if (!AwaitingCreatedSelection || slowNotice || creationFeedbackDeadline.TryArm(CreationWait)) return change;
            creationFeedbackDeadline.Cancel();
            slowNotice = true;
            creationNotice = CreationSlowNotice;
            return new(change.Viewer, new NoticeTransition.Show(CreationSlowNotice));
        }
        if (snapshot.Revision < Volatile.Read(ref pending.PublishedRevision)) return change;
        creation = null;
        if (!AwaitingCreatedSelection) return change;
        DisarmCreation();
        var result = pending.Launch.Result;
        if (result is CreateResult.Failed failed)
        {
            creationNotice = failed.Message;
            return new(change.Viewer, new NoticeTransition.Show(failed.Message));
        }
        if (result is not CreateResult.Created created) return change;
        if (snapshot.FindTab(created.TabId) is not { } tab || tab.SpaceId != created.SpaceId ||
            snapshot.FindSpace(created.SpaceId) is not { } space ||
            (pending.Machine is { } owner ? space.MachineId != owner : space.Id != pending.Space))
            return new(change.Viewer, new NoticeTransition.Clear(CreationSlowNotice));
        return Enter(snapshot, space.MachineId, space, tab, FirstPane(tab.Layout), expandMachine: pending.Machine);
    }

    WorkspaceTransition Reconcile(MultiplexerSnapshot snapshot, TerminalSessionId? requested)
    {
        var since = observed;
        Observe(snapshot);
        var machine = Machine is { } id ? snapshot.FindMachine(id) : null;
        if (Machine != null && (machine == null || machine.AddedRevision > since)) return Enter(snapshot, null, null);
        if (startup) return Start(snapshot, machine);
        if (machine == null) return WorkspaceTransition.Keep();

        bool dropped = machine.DroppedRevision > since;
        if (dropped || machine.State != MachineState.Connected)
        {
            settlingDeadline.Cancel();
            suspended ??= Space;
            Space = null;
            Tab = null;
            Focus = null;
            if (machine.State != MachineState.Connected) return dropped ? WorkspaceTransition.Clear() : WorkspaceTransition.Keep();
        }
        if (suspended is { } desired) return Resume(snapshot, machine, desired, dropped);

        // Follow the live viewer, not a previously saved tab, when a late layout moves it.
        if ((requested ?? Focus) is { } pane && snapshot.FindPlacement(pane) is { } live && live.Machine.Id == Machine)
        {
            if (live.Space.Id != Space || live.Tab.Id != Tab || pane != Focus)
                EnterPane(snapshot, live);
            var executor = snapshot.FindMachine(live.Session.ExecutionMachineId)!;
            bool renew = executor.DroppedRevision > since || executor.AddedRevision > since;
            return renew ? WorkspaceTransition.Select(pane, renew: true) : WorkspaceTransition.Keep();
        }
        // A surviving split can lose a leaf. A missing tab instead waits for exit handoff.
        if (Tab is { } tab && snapshot.FindTab(tab) is { } surviving && surviving.SpaceId == Space)
            return Enter(snapshot, Machine, snapshot.FindSpace(surviving.SpaceId), surviving);
        if (Space is { } space && snapshot.FindSpace(space)?.MachineId != Machine) Space = null;
        Tab = null;
        Focus = null;
        return WorkspaceTransition.Keep();
    }

    static SpaceSnapshot? FirstSpace(MachineSnapshot machine) =>
        machine.Spaces.FirstOrDefault(s => !s.Tabs.IsEmpty) ?? machine.Spaces.FirstOrDefault(s => !s.Settling);

    WorkspaceTransition Resume(MultiplexerSnapshot snapshot, MachineSnapshot machine, SpaceId desired, bool dropped)
    {
        var space = machine.Spaces.FirstOrDefault(s => s.Id == desired);
        bool pending = machine.Settling || space?.Settling == true;
        if (pending && settlingDeadline.TryArm(LayoutWait)) return dropped ? WorkspaceTransition.Clear() : WorkspaceTransition.Keep();
        // A fallback can itself be the new space before its launch reply arrives.
        if ((space == null || pending && space.Tabs.IsEmpty) && !(AwaitingCreatedSelection && creation?.Machine == machine.Id))
            space = FirstSpace(machine);
        // A live fallback ends recovery. Without one, wait for a real placement or confirmation.
        if (pending && (space == null || space.Tabs.IsEmpty)) return WorkspaceTransition.Keep();
        return Enter(snapshot, machine.Id, space, browseOnly: browsing, renew: dropped);
    }

    WorkspaceTransition Start(MultiplexerSnapshot snapshot, MachineSnapshot? machine)
    {
        var launch = snapshot.Launch;
        machine ??= launch == null
            ? snapshot.Machines.FirstOrDefault(m => m.IsLocal) ?? snapshot.Machines.FirstOrDefault()
            : launch.Machine is { } pinned ? snapshot.FindMachine(pinned) : null;
        if (machine == null)
            return Enter(snapshot, null, null, notice: launch == null ? null : "The requested machine is not available.");
        if (machine.State != MachineState.Connected) return Enter(snapshot, machine.Id, null);
        Machine = machine.Id;
        var wait = launch?.Exact == true ? ExactLaunchWait : LayoutWait;
        if ((launch?.Settling ?? machine.Settling) && settlingDeadline.TryArm(wait)) return WorkspaceTransition.Keep();
        if (launch is { Exact: true })
        {
            if (launch.Session is { } target)
            {
                // An optional layout can still be late when the exact pane is already live.
                if (snapshot.FindPlacement(target) is { } live)
                    return EnterPane(snapshot, live, browsing);
                // The timer and a late origin can arrive in the same repaint.
                if (!settlingDeadline.Expired && snapshot.FindBackstage(target) is { } card)
                {
                    var origin = card.OriginSpaceId is { } key ? snapshot.FindSpace(key) : null;
                    return Enter(snapshot, card.OriginMachineId, origin, browseOnly: browsing, card: browsing ? null : target);
                }
            }
            return Enter(snapshot, machine.Id, null, notice: "The requested terminal is not live on this machine.");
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

    void DisarmCreation()
    {
        creationFeedbackDeadline.Cancel();
        slowNotice = false;
        creationNotice = null;
        AwaitingCreatedSelection = false;
    }

    void Navigate()
    {
        NavigationGeneration++;
        DisarmCreation();
    }

    public NoticeTransition EnterBackstage()
    {
        CancelStartup();
        if (!AwaitingCreatedSelection) return new NoticeTransition.Keep();
        bool clear = slowNotice;
        Navigate();
        return clear ? new NoticeTransition.Clear(CreationSlowNotice) : new NoticeTransition.Keep();
    }

    public WorkspaceTransition EnterSpace(MultiplexerSnapshot snapshot, MachineId? machine, SpaceId? space = null)
    {
        Navigate();
        var owner = machine is { } id ? snapshot.FindMachine(id) : null;
        var destination = space is { } key ? snapshot.FindSpace(key) : null;
        return Enter(snapshot, owner?.Id, destination?.MachineId == owner?.Id ? destination : null);
    }

    public WorkspaceTransition ChooseTab(MultiplexerSnapshot snapshot, TabId tab)
    {
        if (snapshot.FindTab(tab) is not { } page) return WorkspaceTransition.Keep();
        return ChoosePane(snapshot, snapshot.FindSpace(page.SpaceId)!, page);
    }

    public WorkspaceTransition FocusPane(MultiplexerSnapshot snapshot, TerminalSessionId pane)
    {
        if (snapshot.FindPlacement(pane) is not { } live) return WorkspaceTransition.Keep();
        return ChoosePane(snapshot, live.Space, live.Tab, pane);
    }

    WorkspaceTransition ChoosePane(MultiplexerSnapshot snapshot, SpaceSnapshot space, TabSnapshot tab, TerminalSessionId? pane = null)
    {
        var previous = Focus;
        var notice = creationNotice;
        Navigate();
        var change = Enter(snapshot, space.MachineId, space, tab, pane);
        // Refocusing revokes launch feedback but preserves unrelated feedback such as a pending close.
        if (Focus != previous) return change;
        return new(change.Viewer, notice == null ? new NoticeTransition.Keep() : new NoticeTransition.Clear(notice));
    }

    WorkspaceTransition EnterPane(MultiplexerSnapshot snapshot, PanePlacement live, bool browseOnly = false) =>
        Enter(snapshot, live.Machine.Id, live.Space, live.Tab, live.Session.Id, browseOnly);

    static TerminalSessionId FirstPane(LayoutNode layout)
    {
        while (layout is SplitNode split) layout = split.First;
        return ((PaneNode)layout).SessionId;
    }

    WorkspaceTransition Enter(MultiplexerSnapshot snapshot, MachineId? machine, SpaceSnapshot? space,
        TabSnapshot? tab = null, TerminalSessionId? pane = null, bool browseOnly = false, bool renew = false,
        TerminalSessionId? card = null, string? notice = null, MachineId? expandMachine = null)
    {
        Observe(snapshot);
        settlingDeadline.Cancel();
        startup = false;
        suspended = null;
        browsing = browseOnly;
        Machine = machine;
        Space = space?.Id;
        Tab = null;
        Focus = null;
        var message = notice == null ? (NoticeTransition)new NoticeTransition.Clear() : new NoticeTransition.Show(notice);
        if (browsing || space == null) return new(new ViewerTransition.Clear(), message, card);
        if (!memory.TryGetValue(space.MachineId, out var last)) memory[space.MachineId] = last = new();
        if (space.Tabs.IsEmpty)
        {
            last.Tabs.Remove(space.Id);
            return new(new ViewerTransition.Clear(), message, card);
        }
        if (tab == null && last.Tabs.TryGetValue(space.Id, out var remembered) &&
            snapshot.FindTab(remembered) is { } saved && saved.SpaceId == space.Id) tab = saved;
        // Reconnect may restore a remembered tab, but an empty destination's first
        // arrival (or a replacement for a lost tab) is not a launch confirmation.
        if (tab == null && AwaitingCreatedSelection && creation?.Space == space.Id) return WorkspaceTransition.Clear();
        tab ??= space.Tabs[0];
        if (pane == null && last.Panes.TryGetValue(tab.Id, out var previous) &&
            snapshot.FindPlacement(previous)?.Tab.Id == tab.Id) pane = previous;
        Tab = last.Tabs[space.Id] = tab.Id;
        Focus = last.Panes[tab.Id] = pane ?? FirstPane(tab.Layout);
        return new(new ViewerTransition.Select(Focus.Value, renew, expandMachine), message, card);
    }

    public void CancelStartup()
    {
        if (!startup) return;
        startup = false;
        settlingDeadline.Cancel();
    }

    public void Dispose()
    {
        disposed = true;
        settlingDeadline.Cancel();
        DisarmCreation();
    }
}
