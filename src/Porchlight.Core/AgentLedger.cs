namespace Porchlight.Core;

// All access under the session gate. Project the exact terminal and machine objects in the published directory.
internal sealed class AgentLedger(Func<Func<bool>, ITimer> scheduleSettle, Func<TerminalRef, ulong, int?> sendSeen)
{
    enum Settlement { Unheld, Held, ElapsedWhileHeld }

    sealed class Entry(TerminalRef target, Machine machine, LiveTerminal terminal)
    {
        public readonly TerminalRef Target = target;
        public Machine Machine = machine;
        public LiveTerminal Terminal = terminal;
        public AgentReport Report => Terminal.Report;
        public NotificationKind? Alert;
        public bool LocalSeen = true, WatchedAtEnd, LocalOnly, UnnumberedEnd;
        public ITimer? Pending;
        public Settlement SettleState;
        public ulong? LastViewedTurn, OptimisticSeen, QueuedSeen;
        // Until Core numbers a finish, a watermark equal to the old turn covers the old turn only.
        public bool Unread => UnnumberedEnd
            ? !LocalSeen && !(Report.Seen > Report.Turn)
            : Report.Seen is { } seen ? Report.Turn > Math.Max(seen, OptimisticSeen ?? 0) : !LocalSeen;
        public AgentStatus Status(bool watched) => Report.State switch {
            AgentStatus.NeedsInput => AgentStatus.NeedsInput, AgentStatus.Working => AgentStatus.Working,
            _ when Pending != null => AgentStatus.Working,
            _ when LocalOnly && watched => AgentStatus.Idle,
            _ => Unread ? AgentStatus.Done : AgentStatus.Idle
        };
        public void ObserveSeen(ulong? previous)
        {
            // An earlier write can echo while a newer watched turn is still queued. A shared
            // decrease, on the other hand, is an explicit mark-unread and must not be overwritten.
            if (Report.Seen == null || Report.Seen < previous || Report.Seen >= OptimisticSeen)
                OptimisticSeen = QueuedSeen = null;
        }
        public void CancelPending() { Pending?.Dispose(); Pending = null; SettleState = Settlement.Unheld; }
    }
    readonly Dictionary<TerminalRef, Entry> entries = [];
    readonly OrderedDictionary<TerminalRef, NotificationChange> changes = [];
    readonly Dictionary<TerminalRef, ulong> offlineViewed = []; // Only while that machine is unavailable.

    readonly Dictionary<int, (Entry Entry, ulong Turn)> writes = [];
    readonly HashSet<TerminalRef> delivered = [];
    TerminalRef? watched;

    public bool Unwatch(TerminalRef target) => watched == target && Watch(null);

    // A delivered prompt can retract without changing its row. A repeated watch must not invalidate itself.
    public bool Watch(TerminalRef? target)
    {
        bool changed = watched != target && watched != null && entries.TryGetValue(watched, out var prior) &&
            prior.Report.State != null && prior.Status(true) != prior.Status(false);
        bool alreadyWatching = watched == target;
        if (!alreadyWatching) projected = null;
        watched = target;
        if (target == null || !entries.TryGetValue(target, out var entry) || entry.Report.State == null) return changed;
        var before = entry.Status(alreadyWatching);
        if (entry.Pending != null) entry.WatchedAtEnd = true;
        MarkSeen(entry);
        bool retracted = Retract(entry, deliveredOnly: true);
        return retracted || changed || before != entry.Status(true);
    }

    void MarkSeen(Entry entry)
    {
        if (!entry.LocalSeen) { entry.LocalSeen = true; projected = null; }
        var turn = entry.Report.Turn;
        if (entry.LastViewedTurn >= turn) return;
        entry.LastViewedTurn = turn;
        if (entry.Report.Seen >= turn) return;
        entry.OptimisticSeen = entry.QueuedSeen = turn;
        projected = null;
        PumpSeen(entry);
    }

    void PumpSeen(Entry entry)
    {
        if (entry.QueuedSeen is not { } turn || writes.Values.Any(w => w.Entry.Target == entry.Target)) return;
        entry.QueuedSeen = null;
        if (sendSeen(entry.Target, turn) is not { } id)
        {
            entry.LocalOnly = true;
            entry.OptimisticSeen = null; // No write to confirm: away from this view the shared label wins.
            return;
        }
        writes.Add(id, (entry, turn));
    }

    public bool AcceptSeen(int id, bool success, out bool changed)
    {
        changed = false;
        if (!writes.Remove(id, out var write)) return false;
        var entry = write.Entry;
        if (!entries.TryGetValue(entry.Target, out var current)) return true;
        if (!success && current == entry && entry.OptimisticSeen == write.Turn)
        {
            bool viewing = entry.Target == watched;
            AgentStatus? before = entry.Report.State == null ? null : entry.Status(viewing);
            entry.OptimisticSeen = null;
            changed = before.HasValue && before != entry.Status(viewing);
            if (changed) projected = null;
        }
        PumpSeen(current);
        return true;
    }

    public IReadOnlyList<NotificationChange> Drain()
    {
        var result = changes.Values.ToArray();
        foreach (var change in result)
            if (change.Notification == null) delivered.Remove(change.Target); else delivered.Add(change.Target);
        changes.Clear();
        return result;
    }

    public void PaneExited(TerminalRef target)
    {
        if (!entries.TryGetValue(target, out var entry)) return;
        entry.CancelPending();
        projected = null;
        Retract(entry);
    }

    public void Close()
    {
        foreach (var entry in entries.Values) { entry.CancelPending(); Retract(entry); }
        entries.Clear(); writes.Clear(); offlineViewed.Clear();
        projected = null; agents = [];
    }

    // Keep the original deadline. If it passes before ownership is known, only a
    // continuing session can still deliver the turn when its hold is confirmed.
    public void Hold(TerminalRef target)
    {
        if (entries.GetValueOrDefault(target) is { Pending: not null, SettleState: Settlement.Unheld } entry)
            entry.SettleState = Settlement.Held;
    }

    public void Publish(MachineDirectory directory, CatalogChanges change)
    {
        var remaining = entries.Keys.ToHashSet();
        foreach (var machine in directory.Machines)
            foreach (var terminal in directory.On(machine))
            {
                var target = terminal.Target;
                remaining.Remove(target);
                var kind = change.For(target);
                entries.TryGetValue(target, out var entry);
                if (entry == null || kind == CatalogEventKind.Replacement || kind == CatalogEventKind.Resync && terminal.Report.Turn < entry.Report.Turn)
                {
                    if (entry != null) Baseline(entry, kind);
                    entries[target] = entry = new(target, machine, terminal);
                    if (kind != CatalogEventKind.Replacement && offlineViewed.Remove(target, out var viewed) && viewed <= terminal.Report.Turn)
                        entry.LastViewedTurn = viewed;
                }
                else
                {
                    var previous = entry.Report;
                    entry.Machine = machine;
                    entry.Terminal = terminal;
                    if (previous.Seen != entry.Report.Seen) entry.ObserveSeen(previous.Seen);
                    if (kind == CatalogEventKind.Resync) Baseline(entry, kind, previous);
                    else if (kind == CatalogEventKind.Rename)
                    {
                        if (entry.SettleState == Settlement.ElapsedWhileHeld) SettleTurn(entry, entry.Report.State, entry.Report.Turn);
                        else entry.SettleState = Settlement.Unheld;
                    }
                    else if (kind is CatalogEventKind.Status or CatalogEventKind.Turn or CatalogEventKind.Labels or
                        CatalogEventKind.Foreground or CatalogEventKind.Title)
                    {
                        if (entry.Report.State == null) Baseline(entry, kind);
                        else Observe(entry, previous, kind);
                    }
                }
                if (target == watched && terminal.Report.State != null) MarkSeen(entry);
            }
        if (remaining.Count == 0 && offlineViewed.Count == 0) return;
        var offline = directory.Machines.Where(m => !m.Available).Select(m => m.Id).ToHashSet();
        foreach (var lost in remaining)
        {
            var entry = entries[lost];
            if (offline.Contains(lost.MachineId) && entry.LastViewedTurn is { } viewed) offlineViewed[lost] = viewed;
            Baseline(entry, change.For(lost)); entries.Remove(lost);
        }
        foreach (var target in offlineViewed.Keys)
            if (!offline.Contains(target.MachineId) || change.BreaksContinuity(target))
                offlineViewed.Remove(target);
    }

    void Observe(Entry entry, AgentReport previous, CatalogEventKind kind)
    {
        if (entry.Pending != null) SettleTurn(entry, previous.State, previous.Turn);
        else if (kind == CatalogEventKind.Turn && previous.Turn != entry.Report.Turn)
        {
            bool viewedFinish = entry.UnnumberedEnd && entry.LocalSeen;
            entry.UnnumberedEnd = false;
            if (viewedFinish && entry.Report.Turn > previous.Turn && entry.Report.Turn - previous.Turn == 1) MarkSeen(entry);
            if (entry.Alert == NotificationKind.Done && !entry.Unread) Retract(entry);
        }
        if (kind == CatalogEventKind.Status) Transition(entry, previous.State);
        if (kind == CatalogEventKind.Labels && NewSharedRead(entry, previous) && (entry.Alert != NotificationKind.Done || !entry.Unread))
            Retract(entry);
    }

    void Baseline(Entry entry, CatalogEventKind cause, AgentReport? previous = null)
    {
        var report = entry.Report;
        entry.CancelPending();
        entry.WatchedAtEnd = false;
        bool sameTurn = previous != null && previous.Turn == report.Turn && previous.State == report.State;
        if (!sameTurn) { entry.LocalSeen = true; entry.UnnumberedEnd = false; }
        if (report.State == null) entry.QueuedSeen = null;
        // A resync never creates an edge. Keep an existing alert only if it still describes this agent.
        bool keep = previous != null && entry.Alert switch {
            NotificationKind.NeedsInput => report.State == AgentStatus.NeedsInput && !NewSharedRead(entry, previous),
            NotificationKind.Done => sameTurn && report.State == AgentStatus.Idle && entry.Unread,
            _ => false
        };
        if (!keep) Retract(entry, deliveredOnly: cause is CatalogEventKind.Resync or CatalogEventKind.Replacement);
    }

    static bool NewSharedRead(Entry entry, AgentReport previous) =>
        previous.Seen != entry.Report.Seen && entry.Report.Seen >= entry.Report.Turn;

    public bool ObserveUnchanged(TerminalRef? target)
    {
        if (target == null || !entries.TryGetValue(target, out var entry) || entry.Pending == null) return false;
        return SettleTurn(entry, entry.Report.State, entry.Report.Turn);
    }

    bool SettleTurn(Entry entry, AgentStatus? endedIn, ulong? leavingWorkingTurn = null)
    {
        entry.CancelPending();
        bool seen = entry.WatchedAtEnd || entry.Target == watched;
        entry.WatchedAtEnd = false;
        entry.UnnumberedEnd = leavingWorkingTurn == entry.Report.Turn;
        entry.LocalSeen = seen;
        if (seen) MarkSeen(entry);
        if (endedIn != AgentStatus.Idle) return false; // The prompt is already visible; only its seen write needed settling.
        projected = null;
        if (!seen && entry.Unread) Notify(entry, NotificationKind.Done); else Retract(entry);
        return true;
    }

    void AwaitTurn(Entry entry)
    {
        entry.WatchedAtEnd = entry.Target == watched;
        ITimer? timer = null;
        entry.Pending = timer = scheduleSettle(() => {
            if (entry.Pending != timer) return false;
            if (entry.SettleState == Settlement.Held)
            {
                entry.SettleState = Settlement.ElapsedWhileHeld;
                return false;
            }
            return SettleTurn(entry, entry.Report.State, entry.Report.Turn);
        });
    }

    void Transition(Entry entry, AgentStatus? previous)
    {
        var state = entry.Report.State;
        if (previous == state) return;
        if (previous == AgentStatus.Working) AwaitTurn(entry);
        if (state == AgentStatus.NeedsInput) Notify(entry, NotificationKind.NeedsInput);
        else if (state == AgentStatus.Idle && previous == AgentStatus.NeedsInput) SettleTurn(entry, state);
        else if (state == AgentStatus.Working) { entry.UnnumberedEnd = false; Retract(entry); }
    }

    void Notify(Entry entry, NotificationKind kind)
    {
        if (entry.Target == watched) return;
        entry.Alert = kind;
        var t = entry.Terminal;
        QueueChange(entry.Target, new(entry.Target, kind, entry.Report.Kind, t.Program,
            entry.Machine.DisplayName, t.Space.DisplayName, t.Title));
    }

    bool Retract(Entry entry, bool deliveredOnly = false)
    {
        if (deliveredOnly && !delivered.Contains(entry.Target))
        {
            entry.Alert = null;
            changes.Remove(entry.Target);
            return false;
        }
        if (entry.Alert == null) return false;
        entry.Alert = null;
        QueueChange(entry.Target, null);
        return true;
    }

    void QueueChange(TerminalRef target, AgentNotification? notification)
    {
        // Raises and retractions both take their place at the latest edge, not the first.
        changes.Remove(target);
        changes.Add(target, new(target, notification));
    }

    MachineDirectory? projected;
    IReadOnlyList<Agent> agents = [];

    public IReadOnlyList<Agent> Agents(MachineDirectory directory)
    {
        if (directory == projected) return agents;
        var backstage = directory.Backstage.ToLookup(t => t.Root?.Target);
        var rows = from m in directory.Machines from t in directory.On(m)
                   where t.Report.State.HasValue
                   let target = t.Target
                   select new Agent(target, m, t, t.Program, entries[target].Status(target == watched),
                       t.Report.Kind, t.Report.StatusMs, backstage[target].ToArray());
        projected = directory;
        return agents = rows.OrderBy(a => a.Status)
            .ThenBy(a => a.Status <= AgentStatus.Done && !a.StatusMs.HasValue)
            .ThenBy(a => a.Status <= AgentStatus.Done ? a.StatusMs : null).ToArray();
    }
}
