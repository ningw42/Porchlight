namespace Porchlight.Core;

// All access under the session gate. Project the exact terminal and machine objects in the published directory.
internal sealed class AgentLedger(Func<Func<bool>, ITimer> scheduleSettle, Func<TerminalRef, ulong, int?> sendSeen)
{
    sealed class Entry(TerminalRef target, HerdMachine machine, LiveTerminal terminal)
    {
        public readonly TerminalRef Target = target;
        public HerdMachine Machine = machine;
        public LiveTerminal Terminal = terminal;
        public AgentReport Report => Terminal.Report;
        public NotificationKind? Alert;
        public bool LocalSeen = true, WatchedAtEnd, LocalOnly;
        public ITimer? Pending;
        public ulong? LastViewedTurn, OptimisticSeen, QueuedSeen, LateViewedTurnAfter;
        public AgentStatus Status(bool watched) => Report.State switch {
            AgentStatus.NeedsInput => AgentStatus.NeedsInput, AgentStatus.Working => AgentStatus.Working,
            _ when Pending != null => AgentStatus.Working,
            _ when LocalOnly && watched => AgentStatus.Idle,
            _ => (Report.Seen is { } seen ? Report.Turn > Math.Max(seen, OptimisticSeen ?? 0) : !LocalSeen) ? AgentStatus.Done : AgentStatus.Idle
        };
        public void ObserveSeen(ulong? previous)
        {
            // An earlier write can echo while a newer watched turn is still queued. A shared
            // decrease, on the other hand, is an explicit mark-unread and must not be overwritten.
            if (Report.Seen == null || Report.Seen < previous || Report.Seen >= OptimisticSeen)
                OptimisticSeen = QueuedSeen = null;
        }
        public void CancelPending() { Pending?.Dispose(); Pending = null; }
    }
    readonly Dictionary<TerminalRef, Entry> entries = [];
    readonly Dictionary<TerminalRef, NotificationChange> changes = [];
    readonly Dictionary<TerminalRef, ulong> offlineViewed = []; // Only while that machine is unavailable.

    readonly Dictionary<int, (Entry Entry, ulong Turn)> writes = [];
    readonly HashSet<TerminalRef> writing = [];
    readonly HashSet<TerminalRef> delivered = [];
    TerminalRef? watched;

    public void Watch(TerminalRef? target)
    {
        if (watched != target) projected = null;
        watched = target;
        if (target == null || !entries.TryGetValue(target, out var entry) || entry.Report.State == null) return;
        if (entry.Pending != null) entry.WatchedAtEnd = true;
        MarkSeen(entry);
        Retract(entry);
        if (!delivered.Contains(target)) changes.Remove(target);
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
        if (entry.QueuedSeen is not { } turn || writing.Contains(entry.Target)) return;
        entry.QueuedSeen = null;
        if (entry.Report.State == null || entry.Report.Seen >= turn) return;
        if (sendSeen(entry.Target, turn) is not { } id)
        {
            entry.LocalOnly = true;
            entry.OptimisticSeen = null; // No write to confirm: away from this view the shared label wins.
            return;
        }
        writes.Add(id, (entry, turn));
        writing.Add(entry.Target);
    }

    public bool AcceptSeen(int id, bool success, out bool changed)
    {
        changed = false;
        if (!writes.Remove(id, out var write)) return false;
        var entry = write.Entry;
        writing.Remove(entry.Target);
        if (!entries.TryGetValue(entry.Target, out var current)) return true;
        if (!success && current == entry && entry.OptimisticSeen == write.Turn)
        {
            bool viewing = entry.Target == watched;
            var before = entry.Status(viewing);
            entry.OptimisticSeen = null;
            changed = before != entry.Status(viewing);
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

    public void Close()
    {
        foreach (var entry in entries.Values) { entry.CancelPending(); Retract(entry); }
        entries.Clear(); writing.Clear(); writes.Clear(); offlineViewed.Clear();
        projected = null; agents = [];
    }

    public void Publish(MachineDirectory directory, CatalogEvent change)
    {
        var remaining = entries.Keys.ToHashSet();
        foreach (var machine in directory.Machines)
            foreach (var terminal in directory.On(machine))
            {
                var target = new TerminalRef(machine.Id, terminal.Address);
                remaining.Remove(target);
                var kind = change.Kind == CatalogEventKind.Resync || change.Address == terminal.Address ? change.Kind : CatalogEventKind.Other;
                entries.TryGetValue(target, out var entry);
                if (entry == null || kind == CatalogEventKind.Replacement || kind == CatalogEventKind.Resync && terminal.Report.Turn < entry.Report.Turn)
                {
                    if (entry != null) Baseline(entry);
                    entries[target] = entry = new(target, machine, terminal);
                    if (offlineViewed.Remove(target, out var viewed) && viewed <= terminal.Report.Turn) entry.LastViewedTurn = viewed;
                    if (kind == CatalogEventKind.Status) Transition(entry, null);
                }
                else
                {
                    var previous = entry.Report;
                    entry.Machine = machine;
                    entry.Terminal = terminal;
                    if (previous.Seen != entry.Report.Seen) entry.ObserveSeen(previous.Seen);
                    if (kind == CatalogEventKind.Resync || entry.Report.State == null)
                        Baseline(entry, preserveRead: previous.Turn == entry.Report.Turn && previous.State == entry.Report.State);
                    else if (change.Address == terminal.Address) Observe(entry, previous, kind);
                }
                if (target == watched && terminal.Report.State != null) MarkSeen(entry);
            }
        if (remaining.Count == 0 && offlineViewed.Count == 0) return;
        var offline = directory.Machines.Where(m => !m.Available).Select(m => m.Id).ToHashSet();
        foreach (var lost in remaining)
        {
            var entry = entries[lost];
            if (offline.Contains(lost.MachineId) && entry.LastViewedTurn is { } viewed) offlineViewed[lost] = viewed;
            Baseline(entry); entries.Remove(lost);
        }
        foreach (var target in offlineViewed.Keys.Where(t => !offline.Contains(t.MachineId)).ToArray()) offlineViewed.Remove(target);
    }

    void Observe(Entry entry, AgentReport previous, CatalogEventKind kind)
    {
        if (entry.Pending != null) SettleTurn(entry, previous.State, previous.Turn);
        else if (kind == CatalogEventKind.Turn && previous.Turn != entry.Report.Turn)
        {
            if (entry.LateViewedTurnAfter == previous.Turn && entry.Report.Turn > previous.Turn && entry.Report.Turn - previous.Turn == 1)
                MarkSeen(entry);
            entry.LateViewedTurnAfter = null;
            if (entry.Alert == NotificationKind.Done && entry.Report.Seen >= entry.Report.Turn) Retract(entry);
        }
        if (kind == CatalogEventKind.Status) Transition(entry, previous.State);
        if (kind == CatalogEventKind.Labels && previous.Seen != entry.Report.Seen && entry.Report.Seen >= entry.Report.Turn) Retract(entry);
    }

    void Baseline(Entry entry, bool preserveRead = false)
    {
        entry.CancelPending();
        if (!preserveRead) entry.LocalSeen = true;
        entry.WatchedAtEnd = false;
        entry.LateViewedTurnAfter = null;
        if (entry.Report.State == null) entry.QueuedSeen = null;
        Retract(entry);
        projected = null;
    }

    public bool ObserveUnchanged(CatalogEvent change)
    {
        var entry = entries.Values.FirstOrDefault(e => e.Target.Address == change.Address);
        if (entry == null) return false;
        if (entry.Pending == null) return false;
        SettleTurn(entry, entry.Report.State, entry.Report.Turn);
        return true;
    }

    void SettleTurn(Entry entry, AgentStatus? endedIn, ulong? leavingWorkingTurn = null)
    {
        entry.CancelPending();
        bool seen = entry.WatchedAtEnd || entry.Target == watched;
        entry.WatchedAtEnd = false;
        if (seen)
        {
            MarkSeen(entry);
            if (leavingWorkingTurn == entry.Report.Turn) entry.LateViewedTurnAfter = entry.Report.Turn;
        }
        if (endedIn != AgentStatus.Idle) return; // A working → blocked turn already raised its prompt.
        bool alreadyRead = entry.Report.Seen > leavingWorkingTurn && entry.Report.Seen >= entry.Report.Turn;
        entry.LocalSeen = seen || alreadyRead;
        projected = null;
        if (entry.LocalSeen) Retract(entry); else Notify(entry, NotificationKind.Done);
    }

    void AwaitTurn(Entry entry)
    {
        entry.WatchedAtEnd = entry.Target == watched;
        ITimer? timer = null;
        entry.Pending = timer = scheduleSettle(() => {
            if (entry.Pending != timer) return false;
            SettleTurn(entry, entry.Report.State, entry.Report.Turn);
            return true;
        });
    }

    void Transition(Entry entry, AgentStatus? previous)
    {
        var state = entry.Report.State;
        if (previous == state) return;
        if (previous == AgentStatus.Working) AwaitTurn(entry);
        if (state == AgentStatus.NeedsInput) Notify(entry, NotificationKind.NeedsInput);
        else if (state == AgentStatus.Idle && previous == AgentStatus.NeedsInput) SettleTurn(entry, state);
        else if (state == AgentStatus.Working) { entry.LateViewedTurnAfter = null; Retract(entry); }
    }

    void Notify(Entry entry, NotificationKind kind)
    {
        if (entry.Report.Parent != null || entry.Target == watched) return;
        entry.Alert = kind;
        var t = entry.Terminal;
        changes[entry.Target] = new(entry.Target, new(entry.Target, kind, entry.Report.Kind, t.Program,
            entry.Machine.DisplayName, t.Space.DisplayName, t.Title));
    }

    void Retract(Entry entry)
    {
        if (entry.Alert == null) return;
        entry.Alert = null;
        changes[entry.Target] = new(entry.Target, null);
    }

    MachineDirectory? projected;
    IReadOnlyList<Agent> agents = [];

    public IReadOnlyList<Agent> Agents(MachineDirectory directory)
    {
        if (directory == projected) return agents;
        var rows = from m in directory.Machines from t in directory.On(m)
                   where t.Report.State.HasValue
                   let target = new TerminalRef(m.Id, t.Address)
                   select new Agent(target, m, t, t.Program, entries[target].Status(target == watched),
                       t.Report.Kind, t.Report.StatusMs, []);
        var children = new Dictionary<TerminalRef, List<Agent>>();
        var all = rows.ToArray();
        foreach (var row in all) children.Add(row.Target, []);
        var roots = new List<Agent>();
        foreach (var row in all)
        {
            var parent = row.Terminal.Report.Parent;
            if (parent?.IndexOf('/') is >= 0 and var slash && (parent[..slash] == row.Machine.Name || parent[..slash] == row.Machine.Id))
                parent = parent[(slash + 1)..];
            if (LiveTerminal.IsLocal(parent) && !row.Machine.IsLocal) parent = $"{row.Machine.Name}/{parent}";
            var siblings = parent != null && children.TryGetValue(new(row.Machine.Id, parent), out var list) ? list : roots;
            siblings.Add(row with { SubAgents = children[row.Target].AsReadOnly() });
        }
        foreach (var list in children.Values) Order(list);
        Order(roots);
        projected = directory;
        return agents = roots.AsReadOnly();
    }

    static void Order(List<Agent> siblings)
    {
        if (siblings.Count < 2) return;
        var sorted = new List<Agent>(siblings.Count);
        foreach (var group in siblings.GroupBy(a => a.Status).OrderBy(g => g.Key))
        {
            if (group.Key is AgentStatus.Working or AgentStatus.Idle) { sorted.AddRange(group); continue; }
            // Without a timestamp keep that catalog slot; stably sort the dated peers into theirs.
            var dated = new Queue<Agent>(group.Where(a => a.StatusMs.HasValue).OrderBy(a => a.StatusMs));
            sorted.AddRange(group.Select(a => a.StatusMs.HasValue ? dated.Dequeue() : a));
        }
        siblings.Clear();
        siblings.AddRange(sorted);
    }
}
