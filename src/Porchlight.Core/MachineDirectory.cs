using System.Text.Json;

namespace Porchlight.Core;

// Keep just picker metadata. SSH targets, via commands, error detail and login data
// belong to the gateway; Porchlight never dials a machine itself.
public sealed record Machine(string Id, string Name, string State, bool IsLocal)
{
    public bool Available => State == "connected";
    internal string AddressOf(string localId) => IsLocal ? localId : $"{Name}/{localId}";
    internal string RouteOf(string localId) => IsLocal ? localId : $"{Id}/{localId}";
    internal string? RouteAlias => IsLocal ? null : Name;
    public string DisplayName => IsLocal ? "Local" : Name;
    public override string ToString() => DisplayName;
}

public sealed record TerminalSpace(string Id, string DisplayName)
{
    internal string? Folder { get; init; }
    public override string ToString() => DisplayName;
}

public sealed class MachineDirectory(IReadOnlyList<Machine> machines, IReadOnlyList<LiveTerminal> terminals)
{
    public IReadOnlyList<Machine> Machines { get; } = machines;
    public IReadOnlyList<LiveTerminal> Terminals { get; } = terminals;
    public IReadOnlyList<BackstageTerminal> Backstage { get; internal set; } = [];
    internal bool Contains(string address, AttachmentRole role) => Terminals.Any(t => t.Address == address) ||
        role == AttachmentRole.Auxiliary && Backstage.Any(t => t.Address == address);
    public string? LayoutWarning { get; internal init; }
    internal bool ExpectsLayouts { get; init; }
    internal IReadOnlySet<(string MachineId, string SpaceId)> PendingPrunes { get; init; } = new HashSet<(string, string)>();
    internal IReadOnlyDictionary<string, TerminalSpace[]> LayoutSpaces { get; init; } = new Dictionary<string, TerminalSpace[]>();
    readonly ILookup<string?, LiveTerminal> byMachine = terminals.ToLookup(t => t.MachineAlias, StringComparer.Ordinal);
    internal IEnumerable<LiveTerminal> On(Machine machine) => machine.Available ? byMachine[machine.RouteAlias] : [];

    public IReadOnlyList<TerminalSpace> SpacesFor(Machine machine)
    {
        if (!machine.Available) return [];
        var saved = LayoutSpaces.GetValueOrDefault(machine.Id) ?? [];
        var ids = saved.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var unsaved = On(machine).Select(t => t.Space).Where(s => ids.Add(s.Id))
            .OrderBy(s => s.Id, StringComparer.Ordinal);
        return [.. saved, .. unsaved];
    }
    // A mirrored terminal can depend on another machine's layout, never on
    // an unrelated outstanding read. Only live, rooted targets enter this set.
    internal HashSet<TerminalRef> PendingPlacements { get; } = [];
    public bool AwaitingLayout(Machine machine, string? address = null) => machine.Available && ExpectsLayouts &&
        (address == null ? !LayoutSpaces.ContainsKey(machine.Id) : PendingPlacements.Contains(new(machine.Id, address)));

    public (Machine? Owner, TerminalSpace? Space) LocateRoot(TerminalRef target)
    {
        var owner = Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
        return (owner, owner == null ? null : StartupSpace(owner, target.Address));
    }

    public TerminalSpace? StartupSpace(Machine machine, string? address)
    {
        var live = On(machine);
        if (address != null) return live.FirstOrDefault(t => t.Address == address)?.Space;
        var spaces = SpacesFor(machine);
        var occupied = live.Select(t => t.Space.Id).ToHashSet(StringComparer.Ordinal);
        return spaces.FirstOrDefault(s => occupied.Contains(s.Id)) ?? spaces.FirstOrDefault();
    }

    public IReadOnlyList<LiveTerminal> TerminalsIn(Machine machine, TerminalSpace space) => TabsInSpace(machine, space.Id);
    internal LiveTerminal[] TabsInSpace(Machine machine, string spaceId) =>
        On(machine).Where(t => t.Space.Id == spaceId).ToArray();

    internal static IReadOnlyList<Machine> ReadMachines(CoreIdentity gateway, JsonElement? listing)
    {
        var machines = new List<Machine> { new(gateway.Id, gateway.Name, "connected", true) };
        if (listing is { } result)
        {
            // The gateway matches the local ID/name first, then the first remote with this ID OR alias.
            var prefixes = new HashSet<string>(StringComparer.Ordinal) { gateway.Id, gateway.Name };
            foreach (var entry in result.GetProperty("machines").EnumerateArray())
            {
                var id = entry.GetProperty("id").GetString();
                var name = entry.GetProperty("name").GetString();
                if (string.IsNullOrEmpty(id) || id.Contains('/') || id.Any(char.IsControl) ||
                    !ValidAlias(name)) throw new InvalidDataException("Invalid machine directory.");
                if (!prefixes.Add(id) || name != id && !prefixes.Add(name!))
                    throw new CoreException("Ambiguous machine directory: IDs and aliases must identify just one machine. Rename conflicting aliases in herdr-core and reconnect.");
                var state = entry.GetProperty("state").GetString();
                if (state is not ("connected" or "connecting" or "needs_login" or "needs_update" or "unreachable")) state = "unavailable";
                machines.Add(new(id, name!, state, false));
            }
        }
        return Array.AsReadOnly(machines.OrderByDescending(m => m.IsLocal).ThenBy(m => m.Name, StringComparer.Ordinal).ToArray());
    }

    internal static bool IsMachineFolder(string? folder)
    {
        if (folder is null or { Length: 0 or > 32767 } || folder.Any(char.IsControl)) return false;
        // An observed cwd is data, not an instruction to contact a third host or open a device.
        static bool DrivePath(ReadOnlySpan<char> path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
            path[1] == ':' && path[2] is '\\' or '/';
        if (folder.StartsWith(@"\\?\", StringComparison.Ordinal)) return DrivePath(folder.AsSpan(4));
        return DrivePath(folder) || folder.StartsWith('/') && (folder.Length == 1 || folder[1] is not ('/' or '\\'));
    }

    internal static bool ValidAlias(string? s) => s is { Length: > 0 and <= 32 } && char.IsAsciiLetterOrDigit(s[0]) &&
        s.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_') && !LiveTerminal.IsLocal(s);
}
