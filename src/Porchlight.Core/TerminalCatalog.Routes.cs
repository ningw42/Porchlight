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

    // A swap or chain can create a mirror on an alias that still names a different
    // owner. Even a previously empty address must stay out of that owner's layout.
    void BufferPossibleReassignment(string alias, string address)
    {
        if (held.Count == 0 || held.ContainsKey(address)) return;
        string id = LiveTerminal.LocalIdOf(address);
        if (!held.Keys.Any(old => LiveTerminal.LocalIdOf(old) == id || Routes.Resolve(old)?.Machine.RouteAlias == alias)) return;
        held.Add(address, new(Sequence));
        if (live.ContainsKey(address)) removedEchoes.Add(address);
    }

    void Release(string address)
    {
        if (!held.Remove(address, out var hold) || hold.Arrival is not { } arrival) return;
        live[address] = arrival.Entry;
        lineage[address] = arrival.Edge;
    }

    public IEnumerable<(string Address, bool Changed)> SettleRemovals(ulong confirmedThrough)
    {
        foreach (var (address, hold) in held)
            if (hold.Sequence <= confirmedThrough)
            {
                removedEchoes.Remove(address);
                // A snapshot omission is spelling-specific: the same snapshot may contain the ID.
                bool wasLive = hold.Missing ? live.Remove(address) : EndLive(address, hold.Sequence);
                Release(address);
                yield return (address, wasLive || live.ContainsKey(address));
            }

        // Rebind and Release have established ownership. Before publishing, end any
        // pre-exit arrivals of that identity, including ones on a formerly unknown alias.
        foreach (var (target, exitedAt) in pendingExits)
        {
            if (exitedAt <= confirmedThrough) pendingExits.Remove(target);
            if (Current(target)?.Live is { } entry && EndLive(entry.Address, exitedAt))
                yield return (entry.Address, true);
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

    public void Rebind(GatewayRoutes previous, IReadOnlyDictionary<string, Machine> current,
        ulong confirmedThrough, ulong requestedAt)
    {
        var aliases = current.Values.Select(m => m.RouteAlias).ToHashSet();
        var moves = new Dictionary<string, (Machine To, ulong Through)>();
        foreach (var old in previous.Machines.Where(m => !m.IsLocal).OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            if (!current.TryGetValue(old.Id, out var machine)) RetireRoute(old, confirmedThrough);
            else if (old.Name != machine.Name)
                moves.Add(old.Name, (machine, aliases.Contains(old.Name) ? confirmedThrough : requestedAt));
        }
        if (moves.Count == 0) return;

        (string Source, string Destination)? Move(string address, ulong sequence)
        {
            if (previous.Resolve(address) is not { Machine.RouteAlias: { } alias } route ||
                !moves.TryGetValue(alias, out var move)) return null;
            // Events first: the removal separates this owner's original record and parent
            // links from the arrival, even when both postdate the prior confirmation.
            if (sequence > move.Through && (!held.TryGetValue(address, out var hold) || sequence > hold.Sequence)) return null;
            return (route.Machine.AddressOf(route.Target.LocalId), move.To.AddressOf(route.Target.LocalId));
        }

        // Lift *all* sources first: two machines can swap names and have the same local IDs.
        // A resync can supersede a missing spelling with another key for the same destination.
        var lifted = new Dictionary<string, (WireRecord Record, Hold? Hold, EchoOrder Order, bool WasAlias)>();
        foreach (var (address, edge) in lineage)
        {
            var updated = edge.Parent is { } parent && Move(parent, edge.ParentSince) is { } next && parent == next.Source
                ? edge with { Parent = next.Destination } : edge;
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
                lifted[move.Destination] = (record, held.GetValueOrDefault(address), order, address == move.Source);
        }
        foreach (var address in held.Keys)
            if (!live.ContainsKey(address) && previous.Resolve(address)?.Machine.RouteAlias is { } alias && moves.ContainsKey(alias))
                Release(address);
        foreach (var (address, (record, hold, order, wasAlias)) in lifted)
        {
            var (source, edge, entry) = record;
            // Only an actual, obsolete alias can produce a late removal echo.
            if (wasAlias && entry != null && hold == null) removedEchoes.Add(source);
            if (lineage.TryGetValue(address, out var buffered)) buffered.SavedSpace = edge.SavedSpace;
            else lineage.Add(address, edge);
            if (entry == null) continue;
            if (live.TryGetValue(address, out var mirror)) live[address] = mirror with { FirstSeen = entry.FirstSeen };
            else if (buffered == null) // A buffered edge without a live mirror already exited.
            {
                live[address] = entry with { Address = address };
                if (hold is { Missing: true }) held[address] = new(hold.Sequence, missing: true);
                else createdEchoes[address] = hold == null ? order : EchoOrder.RemovalFirst;
            }
        }
    }

    void RetireRoute(Machine retired, ulong confirmedThrough)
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
            if (Retired(address) && !live.ContainsKey(address)) Release(address);
    }
}
