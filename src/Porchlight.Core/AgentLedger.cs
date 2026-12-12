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
        public bool LocalSeen = true, WatchedAtEnd;
        public ITimer? Pending;
        public ulong? LastViewedTurn, OptimisticSeen, QueuedSeen;
        public AgentStatus Status => Pending != null ? AgentStatus.Working : Report.State switch {
            AgentStatus.NeedsInput => AgentStatus.NeedsInput, AgentStatus.Working => AgentStatus.Working,
            _ => (Report.Seen is { } seen ? Report.Turn > Math.Max(seen, OptimisticSeen ?? 0) : !LocalSeen) ? AgentStatus.Done : AgentStatus.Idle
        };
        public void CancelPending() { Pending?.Dispose(); Pending = null; }
    }
    readonly Dictionary<TerminalRef, Entry> entries = [];
    readonly Dictionary<TerminalRef, NotificationChange> changes = [];

    readonly Dictionary<int, (Entry Entry, ulong Turn)> writes = [];
    readonly HashSet<TerminalRef> writing = [];
    readonly HashSet<TerminalRef> delivered = [];
    TerminalRef? watched;

    public void Watch(TerminalRef? target)
    {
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
        if (entry.Report.State == null || entry.Report.Seen >= turn || sendSeen(entry.Target, turn) is not { } id) return;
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
            var before = entry.Status;
            entry.OptimisticSeen = null;
            if (changed = before != entry.Status) projected = null;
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
        entries.Clear(); writing.Clear(); writes.Clear();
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
                bool liveStatus = change.Type == "status" && change.Address == terminal.Address;
                if (!entries.TryGetValue(target, out var entry))
                {
                    entries.Add(target, entry = new(target, machine, terminal));
                    if (liveStatus) Transition(entry, null);
                    if (target == watched && terminal.Report.State != null) MarkSeen(entry);
                    continue;
                }
                var previous = entry.Report;
                entry.Machine = machine;
                entry.Terminal = terminal;
                if (previous.Seen != terminal.Report.Seen) entry.OptimisticSeen = null;
                if (terminal.Report.State == null || change.Type == "missed" || change.Address == terminal.Address && change.Type is "created" or "restarted")
                    Baseline(entry);
                else if (change.Address == terminal.Address)
                {
                    if (entry.Pending != null) Complete(entry);
                    if (liveStatus) Transition(entry, previous.State);
                    if (change.Type == "labels" && previous.Seen != entry.Report.Seen && entry.Report.Seen >= entry.Report.Turn)
                        Retract(entry);
                }
                if (target == watched && terminal.Report.State != null) MarkSeen(entry);
            }
        foreach (var lost in remaining) { Baseline(entries[lost]); entries.Remove(lost); }
    }

    void Baseline(Entry entry)
    {
        entry.CancelPending();
        entry.LocalSeen = true;
        entry.WatchedAtEnd = false;
        entry.QueuedSeen = null;
        Retract(entry);
        projected = null;
    }

    public bool ObserveUnchanged(CatalogEvent change)
    {
        var entry = entries.Values.FirstOrDefault(e => e.Target.Address == change.Address);
        if (entry == null) return false;
        if (change.Type is "created" or "restarted") { Baseline(entry); return true; }
        if (entry.Pending == null) return false;
        Complete(entry);
        return true;
    }

    void Complete(Entry entry)
    {
        entry.CancelPending();
        entry.LocalSeen = entry.WatchedAtEnd || entry.Target == watched;
        entry.WatchedAtEnd = false;
        projected = null;
        if (entry.LocalSeen) { MarkSeen(entry); Retract(entry); }
        else Notify(entry, NotificationKind.Done);
    }

    void AwaitTurn(Entry entry)
    {
        entry.WatchedAtEnd = entry.Target == watched;
        ITimer? timer = null;
        entry.Pending = timer = scheduleSettle(() => {
            if (entry.Pending != timer) return false;
            Complete(entry);
            return true;
        });
    }

    void Transition(Entry entry, AgentStatus? previous)
    {
        var state = entry.Report.State;
        if (previous == state) return;
        if (state == AgentStatus.NeedsInput) Notify(entry, NotificationKind.NeedsInput);
        else if (state == AgentStatus.Idle && previous == AgentStatus.Working) AwaitTurn(entry);
        else if (state == AgentStatus.Idle && previous == AgentStatus.NeedsInput) Complete(entry);
        else Retract(entry);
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
                   select new Agent(target, m, t, t.Program, entries[target].Status,
                       t.Report.Kind, t.Report.StatusMs, []);
        var children = new Dictionary<TerminalRef, List<Agent>>();
        var all = rows.ToArray();
        foreach (var row in all) children.Add(row.Target, []);
        var roots = new List<Agent>();
        foreach (var row in all)
        {
            var parent = row.Terminal.Report.Parent;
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
