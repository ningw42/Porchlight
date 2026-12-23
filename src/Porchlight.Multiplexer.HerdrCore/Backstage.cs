namespace Porchlight.Multiplexer.HerdrCore;

// Parent is the nearest live intermediate, never a tab or an exited hop.
internal sealed class BackstageTerminal(TerminalRef target, Machine machine, Machine origin, TerminalSpace? space,
    LiveTerminal? root, BackstageTerminal? parent, string title, ProgramIdentity program, string? folder)
{
    public TerminalRef Target { get; } = target;
    public string Address => Machine.AddressOf(Target.LocalId);
    public Machine Machine { get; } = machine;
    public Machine Origin { get; } = origin;
    public TerminalSpace? Space { get; } = space;
    public LiveTerminal? Root { get; } = root;
    public BackstageTerminal? Parent { get; } = parent;
    public string Title { get; } = title;
    public ProgramIdentity Program { get; } = program;
    public string? Folder { get; } = folder;
    internal ulong FirstSeen { get; init; }
}

internal sealed partial class TerminalCatalog
{
    // Keep only placement facts after exit, including across removal and resync.
    sealed record Edge(string? Parent, string? Label, ulong Sequence)
    {
        public string? SavedSpace;
        public ulong ParentSince { get; init; } = Sequence;
    }
    readonly Dictionary<string, Edge> lineage = [];

    readonly record struct WireRecord(string Address, Edge Edge, Entry? Live)
    {
        // Full records win by sequence. A conflicting snapshot must never promote a child to a tab.
        public bool Supersedes(WireRecord other)
        {
            if (Edge.Sequence != other.Edge.Sequence) return Edge.Sequence > other.Edge.Sequence;
            if ((Edge.Parent == null) != (other.Edge.Parent == null)) return Edge.Parent != null;
            return string.CompareOrdinal(Address, other.Address) < 0;
        }
    }

    // Intake and layout checks can run between mutations and publication. Read the current wire maps.
    WireRecord? Current(TerminalRef target)
    {
        WireRecord? result = null;
        foreach (var address in Routes.Spellings(target))
        {
            if (!lineage.TryGetValue(address, out var edge)) continue;
            var record = new WireRecord(address, edge, live.GetValueOrDefault(address));
            if (result == null || record.Supersedes(result.Value)) result = record;
        }
        return result;
    }

    public bool IsChild(TerminalRef target) => Current(target)?.Edge.Parent != null;
    public bool IsLive(TerminalRef target) => Current(target)?.Live != null;
    WireRecord? Current(string address) => Routes.Resolve(address) is { } route ? Current(route.Target) : null;
    string LiveAddress(string address) => Current(address)?.Live?.Address ?? address;

    Dictionary<TerminalRef, WireRecord> ResolveLineage()
    {
        var records = new Dictionary<TerminalRef, WireRecord>();
        foreach (var (address, edge) in lineage)
        {
            if (Routes.Resolve(address) is not { } route) continue;
            var record = new WireRecord(address, edge, live.GetValueOrDefault(address));
            if (!records.TryGetValue(route.Target, out var prior) || record.Supersedes(prior)) records[route.Target] = record;
        }
        return records;
    }

    IReadOnlyList<BackstageTerminal> ProjectBackstage(MachineDirectory directory, IReadOnlyDictionary<string, SpaceLayout>? layouts,
        IReadOnlyDictionary<TerminalRef, WireRecord> resolvedLineage)
    {
        var spaces = new Dictionary<(string, string), TerminalSpace>();
        foreach (var machine in directory.Machines)
            foreach (var space in directory.SpacesFor(machine)) spaces[(machine.Id, space.Id)] = space;

        var children = resolvedLineage.Where(t => t.Value.Edge.Parent != null)
            .ToLookup(t => Routes.Resolve(t.Value.Edge.Parent)?.Target, t => t.Key);
        var visited = new HashSet<TerminalRef>();
        var tabs = directory.Terminals.ToDictionary(t => t.Target);
        var nodes = new List<BackstageTerminal>();
        var pending = new Stack<(TerminalRef Target, BackstageTerminal? Parent)>();
        foreach (var (root, (_, edge, rootEntry)) in resolvedLineage)
        {
            if (edge.Parent != null || directory.FindMachine(root.MachineId) is not { } origin) continue;
            var tab = tabs.GetValueOrDefault(root);
            var saved = layouts?.GetValueOrDefault(origin.Id)?.Locate(root.LocalId, null).SpaceId;
            if (origin.Available && (saved != null || rootEntry != null)) edge.SavedSpace = saved;
            var id = tab?.Space.Id ?? edge.SavedSpace ?? edge.Label;
            bool awaiting = directory.AwaitingLayout(origin);
            if (id == null && !awaiting || !visited.Add(root)) continue;
            if (awaiting && rootEntry != null) directory.PendingPlacements.Add(root);
            var space = id == null ? null : spaces.GetValueOrDefault((origin.Id, id));
            pending.Push((root, null));
            while (pending.TryPop(out var current))
            {
                foreach (var target in children[current.Target])
                {
                    if (!visited.Add(target)) continue;
                    var parent = current.Parent;
                    if (resolvedLineage[target].Live is { } entry && directory.FindMachine(target.MachineId) is { Available: true } machine)
                    {
                        // Keep the reason a live child is hidden, even at initial negotiation.
                        if (!origin.Available) directory.OfflineSessions.Add(target);
                        else if (awaiting) directory.PendingPlacements.Add(target);
                        if (origin.Available && id != null)
                        {
                            parent = new(target, machine, origin, space, tab, parent, entry.Title, entry.Program.Identity, entry.Folder) {
                                FirstSeen = entry.FirstSeen
                            };
                            nodes.Add(parent);
                        }
                    }
                    pending.Push((target, parent));
                }
            }
        }

        // Sort siblings after collapsing exited hops. Filtering this forest by
        // container or live root preserves depth-first picker order.
        var forest = nodes.OrderBy(t => t.FirstSeen)
            .ThenBy(t => t.Target.LocalId.Length)
            .ThenBy(t => t.Target.LocalId, StringComparer.Ordinal)
            .ThenBy(t => t.Address, StringComparer.Ordinal).Reverse().ToLookup(t => t.Parent);
        var stack = new Stack<BackstageTerminal>(forest[null]);
        nodes.Clear();
        while (stack.TryPop(out var node))
        {
            nodes.Add(node);
            foreach (var child in forest[node]) stack.Push(child);
        }
        return nodes.AsReadOnly();
    }
}
