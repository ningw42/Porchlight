namespace Porchlight.Core;

internal sealed partial class TerminalCatalog
{
    // Removed mirrors remain live until a listing requested after the event confirms their fate.
    sealed class Hold(ulong sequence)
    {
        public readonly ulong Sequence = sequence;
        // A replacement or swap can reuse this exact address before the listing arrives.
        public Entry? Arrival;
        public Edge? Lineage;
    }
    readonly Dictionary<string, Hold> held = [];
    public bool HasHolds => held.Count != 0;

    // In an interleaved swap the first new mirror can occupy the other owner's
    // address before that owner's removal. Keep both originals until the listing.
    void BufferTwin(string address)
    {
        if (held.Count == 0 || held.ContainsKey(address) || !live.ContainsKey(address)) return;
        string id = LiveTerminal.LocalIdOf(address);
        if (!held.Keys.Any(old => LiveTerminal.LocalIdOf(old) == id)) return;
        held.Add(address, new(seq));
        removedEchoes.Add(address);
    }

    void Release(string address)
    {
        if (!held.Remove(address, out var hold) || hold.Arrival == null) return;
        live[address] = hold.Arrival;
        lineage[address] = hold.Lineage!;
    }

    public IEnumerable<(string Address, bool WasLive)> SettleRemovals(ulong confirmedThrough)
    {
        foreach (var (address, hold) in held)
            if (hold.Sequence <= confirmedThrough)
            {
                removedEchoes.Remove(address);
                bool wasLive = live.Remove(address);
                Release(address);
                yield return (address, wasLive);
            }
    }

    readonly HashSet<string> removedEchoes = [], createdEchoes = [];

    public void Rebind(IReadOnlyList<Machine> previous, IReadOnlyDictionary<string, Machine> current,
        ulong confirmedThrough, ulong requestedAt)
    {
        var aliases = current.Values.Select(m => m.RouteAlias).ToHashSet();
        var moves = new Dictionary<string, (Machine To, ulong Through)>();
        foreach (var old in previous.Where(m => !m.IsLocal).OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            if (!current.TryGetValue(old.Id, out var machine)) RetireRoute(old, confirmedThrough);
            else if (old.Name != machine.Name)
                moves.Add(old.Name, (machine, aliases.Contains(old.Name) ? confirmedThrough : requestedAt));
        }
        if (moves.Count == 0) return;

        string? Move(string address, ulong sequence) => LiveTerminal.AliasOf(address) is { } alias &&
            moves.TryGetValue(alias, out var move) && sequence <= move.Through
                ? move.To.AddressOf(LiveTerminal.LocalIdOf(address)) : null;

        // Lift *all* sources first: two machines can swap names and have the same local IDs.
        var lifted = new List<(string Address, Edge Edge, Entry? Entry)>();
        foreach (var (address, edge) in lineage)
        {
            var updated = edge.Parent is { } parent && Move(parent, edge.ParentSince) is { } next
                ? edge with { Parent = next } : edge;
            if (Move(address, edge.Sequence) is not { } destination)
            {
                lineage[address] = updated;
                continue;
            }
            lineage.Remove(address);
            live.Remove(address, out var entry);
            createdEchoes.Remove(address);
            if (entry != null && !held.ContainsKey(address)) removedEchoes.Add(address);
            lifted.Add((destination, updated, entry));
        }
        foreach (var address in held.Keys)
            if (LiveTerminal.AliasOf(address) is { } alias && moves.ContainsKey(alias)) Release(address);
        foreach (var (address, edge, entry) in lifted)
        {
            if (lineage.TryGetValue(address, out var buffered)) buffered.SavedSpace = edge.SavedSpace;
            else lineage.Add(address, edge);
            if (entry == null) continue;
            if (live.TryGetValue(address, out var mirror)) live[address] = mirror with { FirstSeen = entry.FirstSeen };
            else if (buffered == null) // A buffered edge without a live mirror already exited.
            {
                live[address] = entry with { Address = address };
                createdEchoes.Add(address);
            }
        }
    }

    void RetireRoute(Machine retired, ulong confirmedThrough)
    {
        // A replacement's full records can beat machine.list, even at the same addresses.
        foreach (var (address, edge) in lineage)
        {
            if (LiveTerminal.AliasOf(address) == retired.Name)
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
            else if (edge.ParentSince <= confirmedThrough && edge.Parent is { } parent &&
                LiveTerminal.AliasOf(parent) is { } prefix && (prefix == retired.Name || prefix == retired.Id))
            {
                // A local descendant must not silently acquire a different machine's parent.
                lineage[address] = edge with { Parent = "" };
            }
        }
        foreach (var address in held.Keys)
            if (LiveTerminal.AliasOf(address) == retired.Name && !live.ContainsKey(address)) Release(address);
    }
}
