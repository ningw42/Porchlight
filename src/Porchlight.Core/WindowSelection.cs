using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WindowSelection : IDisposable
{
    public const string CreationSlowNotice = "Still waiting for the new shell. Check the machine before trying again.";
    static readonly TimeSpan FeedbackWait = TimeSpan.FromSeconds(10);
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

    IMultiplexer? multiplexer;
    SnapshotCursor? cursor;
    readonly TimeProvider time;
    volatile Action? wake;
    readonly Deadline settlingDeadline, creationFeedbackDeadline;

    public WindowSelection(IMultiplexer multiplexer, TimeProvider time, Action wake, bool browse = false)
    {
        this.multiplexer = multiplexer;
        this.time = time;
        this.wake = wake;
        browsing = browse;
        settlingDeadline = new(time, Wake);
        creationFeedbackDeadline = new(time, Wake);
        cursor = multiplexer.OpenCursor();
        Snapshot = cursor.Current;
        multiplexer.SnapshotChanged += Wake;
    }

    void Wake() => wake?.Invoke();

    public MultiplexerSnapshot Snapshot { get; private set; }
    public MachineId? Machine { get; private set; }
    public SpaceId? Space { get; private set; }
    public TabId? Tab { get; private set; }
    public TerminalSessionId? Focus { get; private set; }
    readonly Dictionary<MachineId, Memory> memory = [];
    bool startup = true, connected, browsing;
    SpaceId? suspended;
    long nextToken;
    long? observed;

    // A fold can cross several destinations. Only the final terminal view and notice reach the window.
    TerminalViewTransition terminalView = new TerminalViewTransition.Keep();
    NoticeTransition notice = new NoticeTransition.Keep();
    TerminalSessionId? card;

    public string? OfflineGuidance => reconnectNotice == null && Machine is { } id ? Snapshot.FindMachine(id)?.OfflineGuidance : null;

    // Update ownership as each reply folds, before a later revision can consume it.
    void ShowNotice(string message, NoticeScope scope = NoticeScope.Sidebar, MachineId? reconnect = null)
    {
        notice = new NoticeTransition.Show(message, scope);
        reconnectNotice = reconnect is { } id ? (id, message) : null;
    }

    void ClearNotice(string? onlyIf = null)
    {
        var clear = new NoticeTransition.Clear(onlyIf);
        if (reconnectNotice is { } prior && !clear.Matches(prior.Message)) return;
        reconnectNotice = null;
        notice = clear;
    }

    // Put the unrendered effects back into the fold. A new destination supersedes
    // them; a retry of the same destination must not look like a no-op.
    internal void RestoreUnappliedNavigation(WindowTransition change)
    {
        terminalView = change.TerminalView;
        notice = change.Notice;
    }

    WindowTransition Finish()
    {
        // A tab can disappear before its pending selection ever reaches the window.
        if (terminalView is TerminalViewTransition.Select target && target.Pane != Focus)
            terminalView = new TerminalViewTransition.Clear();
        var change = new WindowTransition(Snapshot, terminalView, notice, card);
        terminalView = new TerminalViewTransition.Keep();
        notice = new NoticeTransition.Keep();
        card = null;
        return change;
    }

    // Stamping and enqueueing together keeps concurrent replies in revision order. The
    // timeline links every predecessor before a worker can observe the new revision.
    sealed record Completion(long AtRevision, Action Apply);
    readonly Queue<Completion> completions = [];

    void Post(Action apply)
    {
        lock (completions)
        {
            if (multiplexer == null) return;
            completions.Enqueue(new(multiplexer.CurrentSnapshot.Revision, apply));
        }
        Wake();
    }

    public WindowTransition Refresh()
    {
        Fold();
        if (connected)
        {
            if (startup) Start();
            else if (suspended is { } desired && Snapshot.FindMachine(Machine!.Value) is { State: MachineState.Connected } machine)
                Resume(machine, desired);
            CheckCloseDeadlines();
            if (AwaitingCreatedSelection && !slowNotice && !creationFeedbackDeadline.TryArm(FeedbackWait))
            {
                creationFeedbackDeadline.Cancel();
                slowNotice = true;
                ShowNotice(creationNotice = CreationSlowNotice);
            }
        }
        return Finish();
    }

    void Fold()
    {
        var since = observed;
        while (true)
        {
            if (observed != Snapshot.Revision) Observe(since);
            Completion? reply;
            lock (completions)
            {
                if (!completions.TryPeek(out reply) || reply.AtRevision > Snapshot.Revision)
                {
                    if (cursor == null || !cursor.TryAdvance(out var next)) return;
                    ExpireReconnectNotice(next);
                    Snapshot = next;
                    continue;
                }
                completions.Dequeue();
            }
            if (connected) reply.Apply();
        }
    }

    void Observe(long? since)
    {
        var previous = observed;
        observed = Snapshot.Revision;
        if (Snapshot.Connection == ConnectionState.Ended)
        {
            CancelRequests();
            Enter(null, null);
            ShowNotice(Snapshot.Status!, connected ? NoticeScope.Pane : NoticeScope.Sidebar);
            connected = false;
            return;
        }
        if (Snapshot.Connection == ConnectionState.Connecting)
        {
            if (Snapshot.Status != null) ShowNotice(Snapshot.Status);
            return;
        }
        connected = true;
        foreach (var id in memory.Keys)
            if (Snapshot.FindMachine(id) is not { } current || current.AddedRevision > previous) memory.Remove(id);
        var machine = Machine is { } key ? Snapshot.FindMachine(key) : null;
        if (Machine != null && (machine == null || machine.AddedRevision > previous))
        {
            Enter(null, null);
            return;
        }
        if (startup || machine == null) return;
        // Clear once on the drop, not on every unrelated revision while offline.
        // Repeated clears would discard a reconnect refusal in the same fold.
        if (machine.DroppedRevision > previous)
        {
            settlingDeadline.Cancel();
            // Recover a destination, never substitute a neighbor for a pending exit.
            if (exit == null || !exit.Pending && !IsClosingTab(exit.Tab)) suspended ??= Space;
            Space = null;
            ClearSelection();
        }
        if (machine.State != MachineState.Connected) return;
        if (suspended is { } desired)
        {
            if (!machine.Settling && Snapshot.FindSpace(desired)?.Settling != true)
                Resume(machine, desired, machine.DroppedRevision > since);
            return;
        }
        Reconcile(machine);
    }

    static SpaceSnapshot? FirstSpace(MachineSnapshot machine) =>
        machine.Spaces.FirstOrDefault(s => !s.Tabs.IsEmpty) ?? machine.Spaces.FirstOrDefault(s => !s.Settling);

    void Resume(MachineSnapshot machine, SpaceId desired, bool renew = false)
    {
        var space = machine.Spaces.FirstOrDefault(s => s.Id == desired);
        bool pending = machine.Settling || space?.Settling == true;
        if (pending && settlingDeadline.TryArm(LayoutWait)) return;
        // A fallback can itself be the new space before its launch reply arrives.
        if ((space == null || pending && space.Tabs.IsEmpty) && !(AwaitingCreatedSelection && creation?.Machine == machine.Id))
            space = FirstSpace(machine);
        if (pending && (space == null || space.Tabs.IsEmpty)) return;
        Enter(machine.Id, space, browseOnly: browsing, renew: renew);
    }

    void Start()
    {
        var launch = Snapshot.Launch;
        var machine = Machine is { } chosen ? Snapshot.FindMachine(chosen) : launch == null
            ? Snapshot.Machines.FirstOrDefault(m => m.IsLocal) ?? Snapshot.Machines.FirstOrDefault()
            : launch.Machine is { } pinned ? Snapshot.FindMachine(pinned) : null;
        if (machine == null)
        {
            Enter(null, null);
            if (launch != null) ShowNotice("The requested machine is not available.");
            return;
        }
        Machine = machine.Id;
        if (machine.State != MachineState.Connected) { Enter(machine.Id, null); return; }
        var wait = launch?.Exact == true ? ExactLaunchWait : LayoutWait;
        if ((launch?.Settling ?? machine.Settling) && settlingDeadline.TryArm(wait)) return;
        if (launch is not { Exact: true }) { Enter(machine.Id, FirstSpace(machine), browseOnly: browsing); return; }
        if (launch.Session is { } target)
        {
            if (Snapshot.FindPlacement(target) is { } live)
            {
                Enter(live.Machine.Id, live.Space, live.Tab, target, browsing);
                return;
            }
            if (!settlingDeadline.Expired && Snapshot.FindBackstage(target) is { } child)
            {
                var origin = child.OriginSpaceId is { } key ? Snapshot.FindSpace(key) : null;
                Enter(child.OriginMachineId, origin, browseOnly: browsing);
                if (!browsing) card = target;
                return;
            }
        }
        Enter(machine.Id, null);
        ShowNotice("The requested terminal is not live on this machine.");
    }

    public void CancelStartup()
    {
        if (!startup) return;
        startup = false;
        settlingDeadline.Cancel();
    }

    public WindowTransition EnterBackstage()
    {
        CancelStartup();
        if (slowNotice) ClearNotice(CreationSlowNotice);
        DisarmCreation();
        return Finish();
    }

    public WindowTransition EnterSpace(MachineId? machine, SpaceId? space = null)
    {
        DisarmCreation();
        var owner = machine is { } id ? Snapshot.FindMachine(id) : null;
        var destination = space is { } key ? Snapshot.FindSpace(key) : null;
        Enter(owner?.Id, destination?.MachineId == owner?.Id ? destination : null);
        return Finish();
    }

    // Re-enter only for a pending handoff. Otherwise preserve browsing and the mounted pane.
    internal WindowTransition ReselectSpace()
    {
        if (AwaitingCreatedSelection) return EnterSpace(Machine, Space);
        DisarmLaunchFeedback();
        return Finish();
    }

    void DisarmLaunchFeedback()
    {
        if (creationNotice != null) ClearNotice(creationNotice);
        DisarmCreation();
    }

    public WindowTransition ChooseTab(TabId tab)
    {
        if (Snapshot.FindTab(tab) is { } page) ChoosePane(Snapshot.FindSpace(page.SpaceId)!, page);
        return Finish();
    }

    // Reconciliation follows the displayed tab across spaces, even during an exit handoff.
    internal bool StillInSpace(SpaceId space, MultiplexerSnapshot snapshot) => Space == space &&
        Machine is { } owner && snapshot.FindSpace(space)?.MachineId == owner &&
        snapshot.FindMachine(owner) is { State: MachineState.Connected } machine && machine.AddedRevision <= Snapshot.Revision &&
        (exit == null || snapshot.FindTab(exit.Tab) is not { } tab || tab.SpaceId == space);

    internal MultiplexerSnapshot? PublishedSnapshot => multiplexer?.CurrentSnapshot;
    internal bool HasLiveConnection => Snapshot.Connection == ConnectionState.Connected &&
        PublishedSnapshot?.Connection == ConnectionState.Connected;

    internal bool CanFocusPane(TerminalSessionId pane) => PublishedSnapshot?.FindPlacement(pane) != null;

    public WindowTransition FocusPane(TerminalSessionId pane)
    {
        var previous = Focus == pane ? exit : null;
        // Activation may overtake a repaint. Fold the placement and the explicit
        // destination together, without rendering an intermediate pane.
        if (multiplexer != null && multiplexer.CurrentSnapshot != Snapshot) Fold();
        if (Snapshot.FindPlacement(pane) is { } live)
        {
            ChoosePane(live.Space, live.Tab, pane);
            // The fold can select this pane automatically or briefly select a different
            // one. Override automatic focus, but keep renewal tied to the mounted view.
            if (terminalView is TerminalViewTransition.Select selected)
                terminalView = selected with {
                    Focus = HandoffFocus.FromSelection,
                    Renew = selected.Renew || previous?.NeedsRenewal(Snapshot) == true
                };
        }
        return Finish();
    }

    void ChoosePane(SpaceSnapshot space, TabSnapshot tab, TerminalSessionId? pane = null)
    {
        CancelStartup();
        DisarmLaunchFeedback();
        if (Tab != tab.Id || pane != null && Focus != pane) Enter(space.MachineId, space, tab, pane);
    }

    void ClearSelection()
    {
        exit = null;
        Tab = null;
        Focus = null;
        terminalView = new TerminalViewTransition.Clear();
        if (slowNotice) return;
        creationNotice = null;
        // Losing the selected machine can explain a refusal. Preserve it until navigation.
        if (Machine != null || reconnectNotice == null) ClearNotice();
    }

    void Enter(MachineId? machine, SpaceSnapshot? space, TabSnapshot? tab = null, TerminalSessionId? pane = null,
        bool browseOnly = false, bool renew = false, MachineId? expandMachine = null, HandoffFocus focus = HandoffFocus.FromSelection)
    {
        settlingDeadline.Cancel();
        startup = false;
        suspended = null;
        browsing = browseOnly;
        Machine = machine;
        Space = space?.Id;
        ClearSelection();
        if (browsing || space == null) return;
        if (!memory.TryGetValue(space.MachineId, out var last)) memory[space.MachineId] = last = new();
        if (space.Tabs.IsEmpty)
        {
            last.Tabs.Remove(space.Id);
            return;
        }
        if (tab == null && last.Tabs.TryGetValue(space.Id, out var remembered) &&
            Snapshot.FindTab(remembered) is { } saved && saved.SpaceId == space.Id) tab = saved;
        if (tab == null && AwaitingCreatedSelection && creation?.Space == space.Id) return;
        tab ??= space.Tabs[0];
        if (pane == null && last.Panes.TryGetValue(tab.Id, out var previous) &&
            Snapshot.FindPlacement(previous)?.Tab.Id == tab.Id) pane = previous;
        Tab = last.Tabs[space.Id] = tab.Id;
        Focus = last.Panes[tab.Id] = pane ?? tab.Layout.FirstPane();
        var token = new TerminalViewToken(++nextToken);
        exit = new(tab, space, Snapshot.FindMachine(space.MachineId)!, Snapshot.FindSession(Focus.Value)!, token, Snapshot.Revision);
        terminalView = new TerminalViewTransition.Select(Focus.Value, token, focus, renew, expandMachine);
    }

    void CancelRequests()
    {
        settlingDeadline.Cancel();
        foreach (var close in closes.Values) close.Feedback.Cancel();
        closes.Clear();
        reconnecting.Clear();
        reconnectNotice = null;
        creation = null;
        DisarmCreation();
    }

    public void Dispose()
    {
        IMultiplexer publisher;
        lock (completions)
        {
            if (multiplexer == null) return;
            publisher = multiplexer;
            multiplexer = null;
            wake = null;
            completions.Clear();
            cursor = null;
        }
        publisher.SnapshotChanged -= Wake;
        CancelRequests();
    }
}
