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
    public bool IsChild(string address) => lineage.GetValueOrDefault(address)?.Parent != null;

    IReadOnlyList<BackstageTerminal> ProjectBackstage(MachineDirectory directory, IReadOnlyDictionary<string, SpaceLayout>? layouts)
    {
        var routes = new Dictionary<string, Machine>();
        var spaces = new Dictionary<(string, string), TerminalSpace>();
        foreach (var machine in directory.Machines)
        {
            routes[machine.Id] = routes[machine.Name] = machine;
            if (machine.IsLocal) routes[""] = machine;
            foreach (var space in directory.SpacesFor(machine)) spaces[(machine.Id, space.Id)] = space;
        }
        Machine? Execution(string address) => routes.GetValueOrDefault(LiveTerminal.AliasOf(address) ?? "");
        // The gateway localizes mirrored parents too: a bare tN always names Local.
        string? Resolve(string? parent)
        {
            if (parent == null || parent.StartsWith('/')) return null;
            var id = LiveTerminal.LocalIdOf(parent);
            return LiveTerminal.IsLocal(id) ? Execution(parent)?.AddressOf(id) : null;
        }

        // Walk outwards from available origins. With one immutable parent per address,
        // no cycle or missing-parent component can ever be reached from a root.
        var children = lineage.Where(e => e.Value.Parent != null).ToLookup(e => Resolve(e.Value.Parent), e => e.Key);
        var tabs = directory.Terminals.ToDictionary(t => t.Target);
        var nodes = new List<BackstageTerminal>();
        var pending = new Stack<(string Address, BackstageTerminal? Parent)>();
        foreach (var (address, edge) in lineage)
        {
            if (edge.Parent != null || Execution(address) is not { Available: true } origin) continue;
            var root = new TerminalRef(origin.Id, LiveTerminal.LocalIdOf(address));
            var tab = tabs.GetValueOrDefault(root);
            var saved = layouts?.GetValueOrDefault(origin.Id)?.Locate(root.LocalId, null).SpaceId;
            if (saved != null || live.ContainsKey(address)) edge.SavedSpace = saved;
            var id = tab?.Space.Id ?? edge.SavedSpace ?? edge.Label;
            bool awaiting = directory.AwaitingLayout(origin);
            if (id == null && !awaiting) continue;
            if (awaiting && live.ContainsKey(address)) directory.PendingPlacements.Add(root);
            var space = id == null ? null : spaces.GetValueOrDefault((origin.Id, id));
            pending.Push((address, null));
            while (pending.TryPop(out var current))
            {
                foreach (var child in children[current.Address])
                {
                    var parent = current.Parent;
                    if (live.TryGetValue(child, out var entry) && Execution(child) is { Available: true } machine)
                    {
                        var target = new TerminalRef(machine.Id, LiveTerminal.LocalIdOf(child));
                        if (awaiting) directory.PendingPlacements.Add(target);
                        if (id != null)
                        {
                            parent = new(target, machine, origin, space, tab, parent, entry.Title, entry.Program.Name, entry.Folder) {
                                FirstSeen = entry.FirstSeen
                            };
                            nodes.Add(parent);
                        }
                    }
                    pending.Push((child, parent));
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
