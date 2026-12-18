namespace Porchlight.Core;

// Parent is the nearest live intermediate, never a tab or an exited hop.
public sealed class BackstageTerminal(TerminalRef target, Machine machine, Machine origin, TerminalSpace? space,
    LiveTerminal? root, BackstageTerminal? parent, string title, string program, string? folder)
{
    public TerminalRef Target { get; } = target;
    public string Address => Machine.AddressOf(Target.LocalId);
    public Machine Machine { get; } = machine;
    public Machine Origin { get; } = origin;
    public TerminalSpace? Space { get; } = space;
    public LiveTerminal? Root { get; } = root;
    public BackstageTerminal? Parent { get; } = parent;
    public string Title { get; } = title;
    public string Program { get; } = program;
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

    // Rebuild on projection: buffered wire addresses acquire an owner only from the current roster.
    readonly record struct ResolvedTerminal(Machine Machine, Edge Edge, Entry? Live);
    readonly Dictionary<TerminalRef, ResolvedTerminal> resolvedLineage = [];
    public bool IsChild(TerminalRef target) => resolvedLineage.TryGetValue(target, out var t) && t.Edge.Parent != null;
    public bool IsLive(TerminalRef target) => resolvedLineage.GetValueOrDefault(target).Live != null;

    ResolvedTerminal? Projected(string address) => Routes.Resolve(address) is { } route &&
        resolvedLineage.TryGetValue(route.Target, out var terminal) ? terminal : null;

    void ResolveLineage()
    {
        resolvedLineage.Clear();
        foreach (var (address, edge) in lineage)
        {
            if (Routes.Resolve(address) is not { } route) continue;
            // Prefer the latest full record. A conflicting snapshot must never promote a child to a tab.
            if (resolvedLineage.TryGetValue(route.Target, out var prior) && (prior.Edge.Sequence > edge.Sequence ||
                prior.Edge.Sequence == edge.Sequence && prior.Edge.Parent != null && edge.Parent == null)) continue;
            resolvedLineage[route.Target] = new(route.Machine, edge, live.GetValueOrDefault(address));
        }
    }

    IReadOnlyList<BackstageTerminal> ProjectBackstage(MachineDirectory directory, IReadOnlyDictionary<string, SpaceLayout>? layouts)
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
        foreach (var (root, (origin, edge, rootEntry)) in resolvedLineage)
        {
            if (edge.Parent != null || !origin.Available) continue;
            var tab = tabs.GetValueOrDefault(root);
            var saved = layouts?.GetValueOrDefault(origin.Id)?.Locate(root.LocalId, null).SpaceId;
            if (saved != null || rootEntry != null) edge.SavedSpace = saved;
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
                    var (machine, _, entry) = resolvedLineage[target];
                    var parent = current.Parent;
                    if (entry != null && machine.Available)
                    {
                        if (awaiting) directory.PendingPlacements.Add(target);
                        if (id != null)
                        {
                            parent = new(target, machine, origin, space, tab, parent, entry.Title, entry.Program.Name, entry.Folder) {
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
