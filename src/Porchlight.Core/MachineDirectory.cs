using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Porchlight.Core;

// Keep just picker metadata. SSH targets, via commands, error detail and login data
// belong to the gateway; Porchlight never dials a machine itself.
public sealed record Machine(string Id, string Name, string State, bool IsLocal)
{
    internal static bool ValidId([NotNullWhen(true)] string? id) => !string.IsNullOrEmpty(id) && !id.Contains('/') && !id.Any(char.IsControl);
    public bool Available => State == "connected";
    public string? OfflineGuidance => State switch {
        "connected" => null,
        "connecting" => $"Connecting to {DisplayName}… Check progress with hc machine ls.",
        "needs_login" => $"{DisplayName} needs login. Run hc machine login {Name}.",
        "needs_update" => $"{DisplayName} needs an update. Update herdr-core on {DisplayName}.",
        "unreachable" => $"{DisplayName} is unreachable. Check your connection and run hc machine ls.",
        _ => $"{DisplayName} is unavailable. Check its status with hc machine ls."
    };
    internal string AddressOf(string localId) => IsLocal ? localId : $"{Name}/{localId}";
    internal string RouteOf(string localId) => IsLocal ? localId : $"{Id}/{localId}";
    internal string? RouteAlias => IsLocal ? null : Name;
    internal TerminalRef? ResolveAddress(string? address) => address != null && LiveTerminal.IsAddress(address) && LiveTerminal.AliasOf(address) == RouteAlias
        ? new(Id, LiveTerminal.LocalIdOf(address)) : null;
    public string DisplayName => IsLocal ? "Local" : Name;
    public override string ToString() => DisplayName;
}

public sealed record TerminalSpace(string Id, string DisplayName)
{
    internal string? Folder { get; init; }
    public override string ToString() => DisplayName;
}

// A gateway can qualify either end of a lineage link by name or ID, even on Local.
internal sealed class GatewayRoutes
{
    readonly Dictionary<string, Machine> prefixes = [];
    public IReadOnlyList<Machine> Machines { get; }

    public GatewayRoutes(IReadOnlyList<Machine> machines)
    {
        Machines = machines;
        foreach (var machine in machines)
        {
            if (!prefixes.TryAdd(machine.Id, machine) || machine.Name != machine.Id && !prefixes.TryAdd(machine.Name, machine))
                throw new CoreException("Ambiguous machine directory: IDs and aliases must identify just one machine. Rename conflicting aliases in herdr-core and reconnect.");
            if (machine.IsLocal) prefixes[""] = machine;
        }
    }

    public Machine? FindAlias(string? alias) => prefixes.TryGetValue(alias ?? "", out var machine) && machine.RouteAlias == alias
        ? machine : null;

    // Bounded reverse lookup for the catalog's raw wire keys, including Local's bare ID.
    public IEnumerable<string> Spellings(TerminalRef target)
    {
        if (!prefixes.TryGetValue(target.MachineId, out var machine) || machine.Id != target.MachineId) yield break;
        if (machine.IsLocal) yield return target.LocalId;
        if (machine.Name != machine.Id && machine.Name.Length != 0) yield return $"{machine.Name}/{target.LocalId}";
        yield return $"{machine.Id}/{target.LocalId}";
    }

    public bool SameTerminal(string? left, string? right) => left == right ||
        Resolve(left) is { } route && route.Target == Resolve(right)?.Target;

    public (Machine Machine, TerminalRef Target)? Resolve(string? address)
    {
        if (address == null || address.StartsWith('/')) return null;
        var localId = LiveTerminal.LocalIdOf(address);
        return LiveTerminal.IsLocal(localId) && prefixes.TryGetValue(LiveTerminal.AliasOf(address) ?? "", out var machine)
            ? (machine, new(machine.Id, localId)) : null;
    }
}

public sealed class MachineDirectory(IReadOnlyList<Machine> machines, IReadOnlyList<LiveTerminal> terminals)
{
    // The window can coalesce several listings into one repaint. Carry just the last
    // membership and availability breaks for each current ID, not old directories.
    internal long RosterVersion { get; private set; }
    readonly Dictionary<string, (long Added, long Dropped)> transitions = [];
    internal (long Added, long Dropped) LastTransition(string id) => transitions.GetValueOrDefault(id);

    internal void ContinueRoster(MachineDirectory previous)
    {
        RosterVersion = previous.RosterVersion + 1;
        foreach (var machine in Machines)
        {
            var last = previous.LastTransition(machine.Id);
            var old = previous.FindMachine(machine.Id);
            if (old == null) last.Added = RosterVersion;
            else if (old.Available && !machine.Available) last.Dropped = RosterVersion;
            transitions[machine.Id] = last;
        }
    }

    public IReadOnlyList<Machine> Machines { get; } = machines;
    public IReadOnlyList<LiveTerminal> Terminals { get; } = terminals;
    public IReadOnlyList<BackstageTerminal> Backstage { get; internal set; } = [];
    readonly Dictionary<string, Machine> byId = machines.ToDictionary(m => m.Id);
    public Machine? FindMachine(string machineId) => byId.GetValueOrDefault(machineId);
    public bool IsAvailable(string machineId) => FindMachine(machineId) is { Available: true };
    public string AddressOf(TerminalRef target) => FindMachine(target.MachineId)?.AddressOf(target.LocalId) ?? target.LocalId;

    internal Machine? FindAlias(string? alias) => Machines.FirstOrDefault(m => m.RouteAlias == alias);

    // Startup addresses use only the current alias (or a bare local ID).
    public TerminalRef? ResolveAddress(string? address)
    {
        if (address == null) return null;
        var alias = LiveTerminal.AliasOf(address);
        return FindAlias(alias)?.ResolveAddress(address);
    }

    internal bool Contains(TerminalRef target, AttachmentRole role) => Terminals.Any(t => t.Target == target) ||
        role == AttachmentRole.Auxiliary && Backstage.Any(t => t.Target == target);
    public string? LayoutWarning { get; internal init; }
    internal bool ExpectsLayouts { get; init; }
    internal IReadOnlySet<(string MachineId, string SpaceId)> PendingPrunes { get; init; } = new HashSet<(string, string)>();
    internal IReadOnlyDictionary<string, TerminalSpace[]> LayoutSpaces { get; init; } = new Dictionary<string, TerminalSpace[]>();
    readonly ILookup<string, LiveTerminal> byMachine = terminals.ToLookup(t => t.Target.MachineId, StringComparer.Ordinal);
    internal IEnumerable<LiveTerminal> On(Machine machine) => byMachine[machine.Id];

    public IReadOnlyList<TerminalSpace> SpacesFor(Machine machine)
    {
        if (!IsAvailable(machine.Id)) return [];
        var saved = LayoutSpaces.GetValueOrDefault(machine.Id) ?? [];
        var ids = saved.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var unsaved = On(machine).Select(t => t.Space).Where(s => ids.Add(s.Id))
            .OrderBy(s => s.Id, StringComparer.Ordinal);
        return [.. saved, .. unsaved];
    }
    // A mirrored terminal can depend on another machine's layout, never on
    // an unrelated outstanding read. Only live, rooted targets enter this set.
    internal HashSet<TerminalRef> PendingPlacements { get; } = [];
    public bool AwaitingLayout(Machine machine, TerminalRef? target = null) => target != null
        ? PendingPlacements.Contains(target)
        : IsAvailable(machine.Id) && ExpectsLayouts && !LayoutSpaces.ContainsKey(machine.Id);

    public (Machine? Owner, TerminalSpace? Space) LocateRoot(TerminalRef target)
    {
        return FindMachine(target.MachineId) is { Available: true } owner ? (owner, StartupSpace(owner, target)) : (null, null);
    }

    public TerminalSpace? StartupSpace(Machine machine, TerminalRef? target)
    {
        var live = On(machine);
        if (target != null) return live.FirstOrDefault(t => t.Target == target)?.Space;
        var spaces = SpacesFor(machine);
        var occupied = live.Select(t => t.Space.Id).ToHashSet(StringComparer.Ordinal);
        return spaces.FirstOrDefault(s => occupied.Contains(s.Id)) ?? spaces.FirstOrDefault();
    }

    public IReadOnlyList<LiveTerminal> TerminalsIn(Machine machine, TerminalSpace space) => TabsInSpace(machine, space.Id);
    internal LiveTerminal[] TabsInSpace(Machine machine, string spaceId) =>
        On(machine).Where(t => t.Space.Id == spaceId).ToArray();

    internal static GatewayRoutes ReadRoutes(CoreIdentity gateway, JsonElement? listing)
    {
        var machines = new List<Machine> { new(gateway.Id, gateway.Name, "connected", true) };
        if (listing is { } result)
        {
            foreach (var entry in result.GetProperty("machines").EnumerateArray())
            {
                var id = entry.GetProperty("id").GetString();
                var name = entry.GetProperty("name").GetString();
                if (!Machine.ValidId(id) || !ValidAlias(name)) throw new InvalidDataException("Invalid machine directory.");
                var state = entry.GetProperty("state").GetString();
                if (state is not ("connected" or "connecting" or "needs_login" or "needs_update" or "unreachable")) state = "unavailable";
                machines.Add(new(id, name!, state, false));
            }
        }
        return new(Array.AsReadOnly(machines.OrderByDescending(m => m.IsLocal).ThenBy(m => m.Name, StringComparer.Ordinal).ToArray()));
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
