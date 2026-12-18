namespace Porchlight.Core;

internal sealed partial class TerminalCatalog
{
    // Removed mirrors remain live until a listing requested after the event confirms their fate.
    sealed class Hold(ulong sequence, bool missing = false)
    {
        public readonly ulong Sequence = sequence;
        public readonly bool Missing = missing;
        // A replacement or swap can reuse this exact address before the listing arrives.
        public (Entry Entry, Edge Edge)? Arrival;
    }
    readonly Dictionary<string, Hold> held = [];
    // An arrival's alias can still belong to a different machine when its owner exits.
    readonly Dictionary<TerminalRef, ulong> pendingExits = [];
    public bool HasHolds => held.Count != 0;

    void HoldForConfirmation(string address, TerminalRef target)
    {
        held[address] = new(Sequence);
        TerminalHeld?.Invoke(target);
    }

    // A swap or chain can create a mirror on an alias that still names a different
    // owner. Even a previously empty address must stay out of that owner's layout.
    void BufferPossibleReassignment(string address, TerminalRef target, bool created)
    {
        if (held.Count == 0 || held.ContainsKey(address)) return;
        // A restart is ambiguous only if another machine could be moving this ID here.
        if (!held.Keys.Any(old => Routes.Resolve(old)?.Target is { } prior &&
            (prior.MachineId == target.MachineId ? created : prior.LocalId == target.LocalId))) return;
        HoldForConfirmation(address, target);
        if (live.ContainsKey(address)) removedEchoes.Add(address);
    }

    static CatalogEventKind MirrorKind(Entry previous, Entry mirror)
    {
        if (mirror.Restarted) return CatalogEventKind.Replacement;
        // Timestamp and prompt kind affect presentation, not the supervised turn.
        var before = previous.Report;
        var after = mirror.Report;
        return (before.State, before.Turn, before.Seen) == (after.State, after.Turn, after.Seen)
            ? CatalogEventKind.Rename : CatalogEventKind.Resync;
    }

    void Release(string address, Dictionary<TerminalRef, CatalogEventKind> settled)
    {
        if (!held.Remove(address, out var hold) || hold.Arrival is not { } arrival) return;
        if (Routes.Resolve(address) is { } route) settled[route.Target] = CatalogEventKind.Replacement;
        // Never restore a pre-exit arrival over a later full record.
        if (lineage.GetValueOrDefault(address)?.Sequence > arrival.Edge.Sequence) return;
        live[address] = arrival.Entry with { Address = address };
        lineage[address] = arrival.Edge;
    }

    public CatalogChanges ConfirmMachines(GatewayRoutes previous, IReadOnlyDictionary<string, Machine>? current,
        ulong confirmedThrough, ulong requestedAt)
    {
        var settled = new Dictionary<TerminalRef, CatalogEventKind>();
        if (current != null) Rebind(previous, current, confirmedThrough, requestedAt, settled);
        SettleRemovals(requestedAt, settled);
        return new(settled);
    }

    void SettleRemovals(ulong confirmedThrough, Dictionary<TerminalRef, CatalogEventKind> settled)
    {
        foreach (var (address, hold) in held)
            if (hold.Sequence <= confirmedThrough)
            {
                removedEchoes.Remove(address);
                // A snapshot omission is spelling-specific: the same snapshot may contain the ID.
                if (hold.Missing) live.Remove(address); else EndLive(address, hold.Sequence);
                // Without a swap, a removal after the arrival ends that same session.
                if (hold.Arrival is { } arrival && arrival.Edge.Sequence >= hold.Sequence) Release(address, settled);
                else
                {
                    held.Remove(address);
                    if (Routes.Resolve(address) is { } route && !IsLive(route.Target)) settled[route.Target] = CatalogEventKind.Removal;
                }
            }

        // Rebind and Release have established ownership. Before publishing, end any
        // pre-exit arrivals of that identity, including ones on a formerly unknown alias.
        foreach (var (target, exitedAt) in pendingExits)
        {
            if (exitedAt <= confirmedThrough) pendingExits.Remove(target);
            if (Current(target)?.Live is { } entry && EndLive(entry.Address, exitedAt))
                settled[target] = CatalogEventKind.Removal;
        }
    }

    readonly HashSet<string> removedEchoes = [];
    enum EchoOrder { ListingFirst, RemovalFirst }
    readonly Dictionary<string, EchoOrder> createdEchoes = [];

    // A removal followed by a rename is indistinguishable from a split rename echo.
    // Give created until the next scheduled check, never a hint-driven follow-up.
    public void ExpireUnpairedRemovals(ulong requestedAt)
    {
        foreach (var (address, order) in createdEchoes)
            if (order == EchoOrder.RemovalFirst)
            {
                createdEchoes.Remove(address);
                held.TryAdd(address, new(requestedAt, missing: true));
            }
    }

    void Rebind(GatewayRoutes previous, IReadOnlyDictionary<string, Machine> current,
        ulong confirmedThrough, ulong requestedAt, Dictionary<TerminalRef, CatalogEventKind> settled)
    {
        var aliases = current.Values.Select(m => m.RouteAlias).ToHashSet();
        var moves = new Dictionary<string, (Machine To, ulong Through)>();
        foreach (var old in previous.Machines.Where(m => !m.IsLocal).OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            if (!current.TryGetValue(old.Id, out var machine)) RetireRoute(old, confirmedThrough, settled);
            else if (old.Name != machine.Name)
                moves.Add(old.Name, (machine, aliases.Contains(old.Name) ? confirmedThrough : requestedAt));
        }
        if (moves.Count == 0) return;

        (string Source, string Destination, TerminalRef Target)? Move(string address, ulong sequence)
        {
            if (previous.Resolve(address) is not { Machine.RouteAlias: { } alias } route ||
                !moves.TryGetValue(alias, out var move)) return null;
            // Events first: the removal separates this owner's original record and parent
            // links from the arrival, even when both postdate the prior confirmation.
            if (sequence > move.Through && (!held.TryGetValue(address, out var hold) || sequence > hold.Sequence)) return null;
            return (route.Machine.AddressOf(route.Target.LocalId), move.To.AddressOf(route.Target.LocalId), route.Target);
        }

        Edge RebindParent(Edge edge, bool buffered = false)
        {
            if (edge.Parent is not { } parent) return edge;
            // Even a late held arrival follows the move if nobody reused the old alias.
            var since = buffered && Routes.Resolve(parent) == null ? requestedAt : edge.ParentSince;
            return Move(parent, since) is { } next && parent == next.Source ? edge with { Parent = next.Destination } : edge;
        }

        foreach (var hold in held.Values)
            if (hold.Arrival is { } arrival) hold.Arrival = (arrival.Entry, RebindParent(arrival.Edge, buffered: true));

        // Lift *all* sources first: two machines can swap names and have the same local IDs.
        // A resync can supersede a missing spelling with another key for the same destination.
        var lifted = new Dictionary<string, (TerminalRef Target, WireRecord Record, Hold? Hold, EchoOrder Order, bool WasAlias)>();
        foreach (var (address, edge) in lineage)
        {
            var updated = RebindParent(edge);
            if (Move(address, edge.Sequence) is not { } move)
            {
                lineage[address] = updated;
                continue;
            }
            lineage.Remove(address);
            live.Remove(address, out var entry);
            createdEchoes.Remove(address, out var order);
            var record = new WireRecord(address, updated, entry);
            if (!lifted.TryGetValue(move.Destination, out var prior) || record.Supersedes(prior.Record))
                lifted[move.Destination] = (move.Target, record, held.GetValueOrDefault(address), order, address == move.Source);
        }
        var movedHolds = new List<(string Address, Hold Hold)>();
        foreach (var (address, hold) in held)
        {
            if (live.ContainsKey(address) || Move(address, hold.Sequence) is not { } move) continue;
            if (hold.Arrival != null && Routes.Resolve(address) is { } owner && owner.Target != move.Target)
            {
                // A reused alias holds the incoming owner's mirror. Pair it below.
                Release(address, settled);
                continue;
            }
            held.Remove(address);
            // Only a live mirror without an arrival can be a split rename echo. A
            // replacement or an already lost mirror still needs its original confirmation.
            if (hold.Arrival != null || !lifted.TryGetValue(move.Destination, out var prior) || prior.Record.Live == null)
                movedHolds.Add((move.Destination, hold));
        }
        foreach (var (address, hold) in movedHolds)
        {
            // Apply subsequent partial updates to the newest full record, without
            // publishing it or losing the restart while confirmation is outstanding.
            if (hold.Arrival is { } arrival && lineage.TryGetValue(address, out var newer) && newer.Sequence > arrival.Edge.Sequence)
            {
                if (!live.TryGetValue(address, out var mirror)) continue; // The newer mirror already exited.
                hold.Arrival = (mirror with { Restarted = mirror.Restarted || arrival.Entry.Restarted }, newer);
            }
            held[address] = hold;
        }
        foreach (var (address, (target, record, hold, order, wasAlias)) in lifted)
        {
            var (source, edge, entry) = record;
            // Only an actual, obsolete alias can produce a late removal echo.
            if (wasAlias && entry != null && hold == null) removedEchoes.Add(source);
            if (lineage.TryGetValue(address, out var buffered)) buffered.SavedSpace = edge.SavedSpace;
            else lineage.Add(address, edge);
            if (entry == null) continue;
            if (held.ContainsKey(address))
            {
                lineage[address] = edge;
                live[address] = entry with { Address = address };
                continue;
            }
            if (live.TryGetValue(address, out var mirror))
            {
                settled[target] = MirrorKind(entry, mirror);
                live[address] = mirror with { FirstSeen = entry.FirstSeen };
            }
            else if (buffered != null) settled[target] = CatalogEventKind.Removal; // The mirror already exited.
            else
            {
                settled[target] = CatalogEventKind.Rename;
                live[address] = entry with { Address = address };
                if (hold is { Missing: true }) held[address] = new(hold.Sequence, missing: true);
                else createdEchoes[address] = hold == null ? order : EchoOrder.RemovalFirst;
            }
        }
    }

    void RetireRoute(Machine retired, ulong confirmedThrough, Dictionary<TerminalRef, CatalogEventKind> settled)
    {
        bool Retired(string address) => LiveTerminal.AliasOf(address) is { } prefix &&
            (prefix == retired.Name || prefix == retired.Id);

        // A replacement's full records can beat machine.list, even at the same addresses.
        foreach (var (address, edge) in lineage)
        {
            if (Retired(address))
            {
                // Even a newer full record may have been projected through the old layout.
                edge.SavedSpace = null;
                if (edge.Sequence <= confirmedThrough)
                {
                    lineage.Remove(address);
                    live.Remove(address);
                    createdEchoes.Remove(address);
                }
            }
            else if (edge.ParentSince <= confirmedThrough && edge.Parent is { } parent && Retired(parent))
            {
                // A local descendant must not silently acquire a different machine's parent.
                lineage[address] = edge with { Parent = "" };
            }
        }
        foreach (var address in held.Keys)
            if (Retired(address) && !live.ContainsKey(address)) Release(address, settled);
    }
}
