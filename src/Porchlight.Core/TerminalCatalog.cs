using System.Text.Json;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed record TerminalRef(string MachineId, string LocalId)
{
    public string MachineId { get; } = Machine.ValidId(MachineId) ? MachineId :
        throw new ArgumentException("Expected a core ID.", nameof(MachineId));
    public string LocalId { get; } = LiveTerminal.IsLocal(LocalId) ? LocalId :
        throw new ArgumentException("Expected a bare terminal ID.", nameof(LocalId));
}

public sealed record LiveTerminal
{
    public LiveTerminal(Machine machine, string localId, string? name, TerminalSpace space)
    {
        Target = new(machine.Id, localId);
        Address = machine.AddressOf(localId);
        Name = name;
        Space = space;
        Title = name ?? Address;
    }

    public TerminalRef Target { get; }
    public string Address { get; }
    public string? Name { get; }
    public TerminalSpace Space { get; }
    internal const string SpaceLabel = "porchlight.space", SeenLabel = "porchlight.seen";
    internal string? Folder { get; init; }
    internal AgentReport Report { get; init; } = new();
    internal string Program { get; init; } = "";
    public string Title { get; init; }
    // The compact header is just Title. Details/automation also disambiguate identical captions.
    public string Label => Name == null || Name == Title ? $"{Address} · {Title}" : $"{Address} · {Name} · {Title}";
    // The gateway mirrors tN (local) and alias/tN (directly configured machine).
    internal static string LocalIdOf(string address) => address[(address.IndexOf('/') + 1)..];
    internal static string? AliasOf(string address) => address.IndexOf('/') is >= 0 and var slash ? address[..slash] : null;
    public override string ToString() => Label;
    internal static bool IsAddress(string? address)
    {
        if (IsLocal(address)) return true;
        int slash = address?.IndexOf('/') ?? -1;
        return slash > 0 && MachineDirectory.ValidAlias(address![..slash]) && IsLocal(address[(slash + 1)..]);
    }
    // Match id_shaped in herdr-core: t1..t9, then t10..t1z, etc. No vowels or lowercase L.
    const string IdAlphabet = "0123456789bcdfghjkmnpqrstvwxyz";
    internal static bool IsLocal(string? id) => id is { Length: >= 2 } && id[0] == 't' && id[1] is >= '1' and <= '9' &&
        id.AsSpan(2).IndexOfAnyExcept(IdAlphabet) < 0;
}

// Single reader. Derive names and allowlist structured status at ingestion, never retain command lines or report text.
internal enum CatalogEventKind { Other, Resync, Rename, Replacement, Status, Labels, Turn, Foreground, Title, Removal }
internal readonly record struct CatalogChanges(CatalogEventKind Kind, TerminalRef? Target)
{
    readonly IReadOnlyDictionary<TerminalRef, CatalogEventKind>? settled;
    public CatalogChanges(IReadOnlyDictionary<TerminalRef, CatalogEventKind> settled)
        : this(CatalogEventKind.Other, null) => this.settled = settled;

    public bool HasSettled => settled?.Count > 0;
    public bool IsSnapshot => Kind == CatalogEventKind.Resync && Target == null;

    static bool BreaksContinuity(CatalogEventKind kind) => kind is CatalogEventKind.Replacement or CatalogEventKind.Removal;
    public bool BreaksContinuity(TerminalRef target) => BreaksContinuity(For(target));

    // A rename mirror is not terminal activity, even when it refreshes the agent's report.
    static bool IsActivity(CatalogEventKind kind) => BreaksContinuity(kind) || kind is CatalogEventKind.Status or
        CatalogEventKind.Turn or CatalogEventKind.Labels or CatalogEventKind.Foreground or CatalogEventKind.Title;

    public IEnumerable<string> ActiveMachines()
    {
        if (Target != null && IsActivity(Kind)) yield return Target.MachineId;
        if (settled != null)
            foreach (var (target, kind) in settled)
                if (IsActivity(kind)) yield return target.MachineId;
    }

    public CatalogEventKind For(TerminalRef target) => IsSnapshot || Target == target ? Kind :
        settled?.GetValueOrDefault(target) ?? CatalogEventKind.Other;
}

internal sealed partial class TerminalCatalog
{
    readonly string home = ViewerHome();
    readonly ProgramNames programs = ProgramNames.Load();
    static string ViewerHome()
    {
        var userHome = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        if (!string.IsNullOrEmpty(userHome)) return userHome;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length != 0 ? profile : "/";
    }

    sealed record Entry(string Address, string? Name, string? SpaceLabel, AgentReport Report,
        ulong FirstSeen, string? LaunchFolder, string? ForegroundFolder,
        ProgramName Launch, ProgramName? Foreground, ProgramName? Agent, string? TitleCandidate)
    {
        // Only a creation can turn out to be a rename echo. Partial observations keep this fact.
        public bool Restarted { get; init; }
        public string? Folder => ForegroundFolder ?? LaunchFolder;
        public ProgramName Program => Agent ?? Foreground ?? Launch;
        public string Title => TabTitles.Format(Address, Name, Program, Agent != null, TitleCandidate);
        public LiveTerminal Describe(Machine machine, string localId, TerminalSpace space) => new(machine, localId, Name, space) {
            Report = Report, Folder = Folder, Program = Program.Name, Title = Title
        };
    }
    readonly Dictionary<string, Entry> live = new(StringComparer.Ordinal);
    readonly MemoryStream partial = new();
    // Wire sequence filters stale events. A missed snapshot can repeat it, but must
    // still sort strictly after any listing already dispatched by this reader.
    ulong wireSequence;
    public ulong Sequence { get; private set; }
    public event Action<TerminalRef>? TerminalHeld;
    public event Action<string>? UnavailableAlias;
    public event Action<string?>? DocumentChanged;
    public event Action? Resynced;

    public GatewayRoutes Routes { get; set; } = new([]);

    public MachineDirectory Directory(IReadOnlyDictionary<string, SpaceLayout>? layouts = null,
        Func<Machine, string, string?>? checkoutTop = null, string? layoutWarning = null,
        IReadOnlySet<(string MachineId, string SpaceId)>? pendingPrunes = null)
    {
        var visible = new List<LiveTerminal>();
        var layoutSpaces = new Dictionary<string, TerminalSpace[]>();
        var resolvedLineage = ResolveLineage();
        var roots = resolvedLineage.Where(t => t.Value.Edge.Parent == null && t.Value.Live != null)
            .ToLookup(t => t.Key.MachineId, t => (t.Key.LocalId, Entry: t.Value.Live!));
        foreach (var machine in Routes.Machines.Where(m => m.Available))
        {
            var saved = layouts?.GetValueOrDefault(machine.Id);
            var layout = saved ?? new SpaceLayout();
            string? CheckoutFolder(string? cwd) => cwd == null || machine.IsLocal && cwd == home ? cwd : checkoutTop?.Invoke(machine, cwd) ?? cwd;
            var names = new Dictionary<string, TerminalSpace>(StringComparer.Ordinal);

            var tabs = roots[machine.Id].Select(t => (t.LocalId, t.Entry, Place: layout.Locate(t.LocalId, t.Entry.SpaceLabel)))
                .OrderBy(t => t.Place.Order).ThenBy(t => t.Entry.FirstSeen)
                .ThenBy(t => t.LocalId.Length).ThenBy(t => t.LocalId, StringComparer.Ordinal);
            foreach (var (localId, entry, place) in tabs)
            {
                if (place.SpaceId is not { } id) continue;
                if (!names.TryGetValue(id, out var space))
                    names[id] = space = layout.DescribeSpace(id, CheckoutFolder(entry.Folder), home);
                visible.Add(entry.Describe(machine, localId, space));
            }
            if (saved != null) layoutSpaces[machine.Id] = layout.OrderedIds
                .Select(id => names.GetValueOrDefault(id) ?? layout.DescribeSpace(id, null, home)).ToArray();
        }
        var directory = new MachineDirectory(Routes.Machines, visible.AsReadOnly()) {
            LayoutSpaces = layoutSpaces, ExpectsLayouts = layouts != null, LayoutWarning = layoutWarning,
            PendingPrunes = pendingPrunes ?? new HashSet<(string, string)>()
        };
        if (Routes.Machines.Any(m => !m.Available))
            foreach (var (target, record) in resolvedLineage)
                if (record.Live != null && !directory.IsAvailable(target.MachineId)) directory.OfflineSessions.Add(target);
        directory.Backstage = ProjectBackstage(directory, layouts, resolvedLineage);
        return directory;
    }

    public void Snapshot(JsonElement p)
    {
        wireSequence = p.GetProperty("seq").GetUInt64();
        Sequence++;
        removedEchoes.Clear(); createdEchoes.Clear(); held.Clear(); pendingExits.Clear();
        var absent = live.Keys.ToHashSet();
        foreach (var t in p.GetProperty("terminals").EnumerateArray())
        {
            if (Wire.Text(t, "address") is { } address) absent.Remove(address);
            Update(t, snapshot: true);
        }
        foreach (var address in absent)
        {
            if (!live.ContainsKey(address)) continue; // An explicit exit may already have ended every spelling.
            if (Routes.Resolve(address) is { Machine.IsLocal: false }) held[address] = new(Sequence, missing: true);
            else live.Remove(address);
        }
    }

    // Unbound aliases may arrive before machine.list. A core ID need not be a valid alias.
    bool Accepts(string? address) => LiveTerminal.IsAddress(address) || Routes.Resolve(address) != null;

    // An explicit exit ends all spellings. Settling a provisional removal must preserve
    // newer records and let Release publish its buffered arrival.
    bool EndLive(string address, ulong? through = null)
    {
        bool removed = false;
        var route = Routes.Resolve(address);
        if (through == null && route is { Machine.IsLocal: false } remote) pendingExits[remote.Target] = Sequence;
        IEnumerable<string> spellings = route is { } known ? Routes.Spellings(known.Target) : [address];
        foreach (var key in spellings)
        {
            if (through != null && lineage.GetValueOrDefault(key)?.Sequence > through) continue;
            if (through == null && held.GetValueOrDefault(key)?.Arrival == null) held.Remove(key);
            createdEchoes.Remove(key);
            removed |= live.Remove(key);
        }
        return removed;
    }

    bool Update(JsonElement t, bool snapshot = false, bool restarted = false)
    {
        var id = t.GetProperty("address").GetString();
        if (!Accepts(id)) return false;
        t.TryGetProperty("labels", out var labels);
        var label = Wire.Text(labels, LiveTerminal.SpaceLabel);
        // A malformed non-null parent cannot turn a labelled descendant into a root.
        var parent = t.TryGetProperty("parent", out var field) && field.ValueKind != JsonValueKind.Null
            ? Wire.Text(t, "parent") ?? "" : null;
        var state = t.GetProperty("state").GetString();
        if (state is not ("live" or "finished")) return EndLive(id!);
        var current = Current(id!);
        var prior = current?.Edge ?? lineage.GetValueOrDefault(id!);
        // A resync can repeat a retired parent even when the child's spelling changed.
        if (snapshot && prior?.Parent == "" && parent != null) parent = "";
        var edge = new Edge(parent, label, Sequence) {
            ParentSince = snapshot && prior != null && Routes.SameTerminal(prior.Parent, parent) ? prior.ParentSince : Sequence
        };
        if (state != "live" || t.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
        {
            lineage[id!] = edge with { SavedSpace = prior?.SavedSpace };
            return EndLive(id!) || prior == null || prior.Parent != parent || prior.Label != label;
        }
        var report = ReadStatus(t, new(Turn: Wire.Number(t, "turn") ?? 0, Seen: Seen(labels)));
        t.TryGetProperty("foreground", out var fg);
        var existing = live.GetValueOrDefault(id!);
        var firstSeen = existing?.FirstSeen ?? current?.Live?.FirstSeen ?? Sequence;
        // A later creation can refresh an unconfirmed arrival, not undo its restart.
        var hold = held.GetValueOrDefault(id!);
        if (!snapshot && (hold?.Arrival?.Entry.Restarted == true || current == null && existing?.Restarted == true))
            restarted = true;
        var entry = new Entry(id!, Wire.Text(t, "name"), label, report, firstSeen,
            Folder(t), Folder(fg), programs.FromArgv(t) ?? programs.Shell, programs.FromArgv(fg), Agent(t),
            TabTitles.Candidate(Wire.Text(t, "title"))) { Restarted = restarted };
        if (hold != null)
        {
            hold.Arrival = (entry with { FirstSeen = Sequence }, edge);
            return false;
        }
        edge.SavedSpace = prior?.SavedSpace;
        lineage[id!] = edge;
        if (existing == entry && prior?.Parent == parent) return false;
        live[id!] = entry;
        return true;
    }

    static string? Folder(JsonElement record) => Wire.Text(record, "cwd");

    static ulong? Seen(JsonElement labels) => ulong.TryParse(Wire.Text(labels, LiveTerminal.SeenLabel),
        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;

    static AgentReport ReadStatus(JsonElement data, AgentReport prior)
    {
        data.TryGetProperty("status", out var status);
        AgentStatus? state = Wire.Text(status, "state") switch {
            "blocked" or "error" => AgentStatus.NeedsInput, "working" => AgentStatus.Working,
            "done" or "idle" => AgentStatus.Idle, _ => null // Done is a non-busy turn that hasn't been seen.
        };
        return prior with { State = state, StatusMs = Wire.Number(data, "status_ms"),
            Kind = state != AgentStatus.NeedsInput ? null : Wire.Text(status, "kind") switch {
                "permission" => InputRequest.Permission, "question" => InputRequest.Question, "auth" => InputRequest.Auth, _ => null
            } };
    }

    ProgramName? Agent(JsonElement data) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty("status", out var status) &&
        Wire.Text(status, "app") is { } app ? programs.Agent(app) : null;

    bool Observe(CatalogEventKind kind, string address, JsonElement data)
    {
        var hold = held.GetValueOrDefault(address);
        var prior = hold?.Arrival?.Entry ?? live.GetValueOrDefault(address);
        if (prior == null) return false;
        var updated = kind switch {
            CatalogEventKind.Labels when data.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object =>
                prior with { SpaceLabel = Wire.Text(labels, LiveTerminal.SpaceLabel), Report = prior.Report with { Seen = Seen(labels) } },
            CatalogEventKind.Foreground => prior with { ForegroundFolder = Folder(data), Foreground = programs.FromArgv(data) },
            CatalogEventKind.Status => prior with { Agent = Agent(data), Report = ReadStatus(data, prior.Report) },
            CatalogEventKind.Turn when Wire.Number(data, "turn") is { } turn => prior with {
                Report = prior.Report with { Turn = turn } },
            CatalogEventKind.Title => prior with { TitleCandidate = TabTitles.Candidate(Wire.Text(data, "title")) },
            _ => prior
        };
        if (updated == prior) return false;
        if (hold?.Arrival is { } arrival)
        {
            var edge = kind == CatalogEventKind.Labels ? arrival.Edge with { Label = updated.SpaceLabel } : arrival.Edge;
            hold.Arrival = (updated, edge);
            return false;
        }
        live[address] = updated;
        if (kind == CatalogEventKind.Labels)
        {
            lineage[address] = lineage[address] with { Label = updated.SpaceLabel };
            return true;
        }
        // Keep hidden observations for later (e.g. the agent clears its status); don't redraw for them.
        return updated.Report != prior.Report || updated.Folder != prior.Folder || updated.Agent != prior.Agent ||
            (updated.Agent == null ? updated.Foreground != prior.Foreground : updated.TitleCandidate != prior.TitleCandidate);
    }

    public bool Consume(ReadOnlySpan<byte> bytes, Func<CatalogChanges, bool, bool> observed)
    {
        bool changed = false;
        while (!bytes.IsEmpty)
        {
            int newline = bytes.IndexOf((byte)'\n');
            var segment = newline < 0 ? bytes : bytes[..newline];
            if (partial.Length + segment.Length > Wire.MaxFrame) throw new InvalidDataException("Oversized event line.");
            partial.Write(segment);
            if (newline < 0) break;
            var line = partial.GetBuffer().AsMemory(0, (int)partial.Length);
            try
            {
                using var doc = JsonDocument.Parse(line);
                changed |= Apply(doc.RootElement, observed);
            }
            finally { ClearPartialLine(); }
            bytes = bytes[(newline + 1)..];
        }
        return changed;
    }

    public void ClearPartialLine()
    {
        partial.GetBuffer().AsSpan(0, (int)partial.Length).Clear();
        partial.SetLength(0);
    }

    bool Apply(JsonElement msg, Func<CatalogChanges, bool, bool> observed)
    {
        var p = msg.GetProperty("params");
        switch (msg.GetProperty("method").GetString())
        {
            case "missed":
                if (p.GetProperty("seq").GetUInt64() < wireSequence) return false;
                Snapshot(p);
                Resynced?.Invoke();
                return observed(new(CatalogEventKind.Resync, null), true);
            case "event":
                ulong next = p.GetProperty("seq").GetUInt64();
                if (next <= wireSequence) return false;
                wireSequence = next;
                Sequence++;
                var type = p.GetProperty("type").GetString();
                if (type == "doc")
                {
                    var alias = Wire.Text(p, "machine");
                    if (p.TryGetProperty("machine", out var origin) && origin.ValueKind != JsonValueKind.Null && !MachineDirectory.ValidAlias(alias))
                        return false;
                    if (alias != null && Routes.FindAlias(alias) is not { Available: true }) UnavailableAlias?.Invoke(alias);
                    if (Wire.Text(p.GetProperty("data"), "name") == LayoutDocument.Name) DocumentChanged?.Invoke(alias);
                    return false;
                }
                if (!p.TryGetProperty("terminal", out var terminal) || terminal.GetString() is not { } address || !Accepts(address)) return false;
                if (type == "removed" && removedEchoes.Remove(address))
                {
                    // Until the roster confirms a swap, this could be the arrival's own removal.
                    if (held.TryGetValue(address, out var pending)) held[address] = new(Sequence) { Arrival = pending.Arrival };
                    return false;
                }
                var route = Routes.Resolve(address);
                var owner = route?.Machine;
                if (type == "removed" && route is { Machine.IsLocal: false } remote)
                {
                    var source = LiveAddress(address);
                    createdEchoes.Remove(source);
                    held[source] = new(Sequence);
                    TerminalHeld?.Invoke(remote.Target);
                    return false;
                }
                var prefix = LiveTerminal.AliasOf(address);
                if (prefix != null && owner is not { Available: true }) UnavailableAlias?.Invoke(owner?.RouteAlias ?? prefix);
                p.TryGetProperty("data", out var data);
                var kind = type switch {
                    "status" => CatalogEventKind.Status, "turn" => CatalogEventKind.Turn, "labels" => CatalogEventKind.Labels,
                    "foreground" => CatalogEventKind.Foreground, "title" => CatalogEventKind.Title,
                    "created" or "restarted" when Wire.Text(data, "address") == address => CatalogEventKind.Replacement,
                    "removed" or "finished" or "lost" => CatalogEventKind.Removal, _ => CatalogEventKind.Other
                };
                if (kind is CatalogEventKind.Status or CatalogEventKind.Turn or CatalogEventKind.Labels && data.ValueKind != JsonValueKind.Object)
                    return false;
                if (kind == CatalogEventKind.Replacement && createdEchoes.Remove(address) && type == "created")
                    kind = CatalogEventKind.Rename;
                if (kind == CatalogEventKind.Replacement)
                {
                    removedEchoes.Remove(address); // A new owner can reuse an unacknowledged old address.
                    if (prefix != null && route is { } bound && bound.Machine.RouteAlias == prefix)
                        BufferPossibleReassignment(address, bound.Target, type == "created");
                }
                if (kind == CatalogEventKind.Removal) return observed(new(kind, route?.Target), EndLive(address));
                if (kind is not (CatalogEventKind.Replacement or CatalogEventKind.Rename) && !held.ContainsKey(address))
                    address = LiveAddress(address);
                if (kind != CatalogEventKind.Replacement && held.GetValueOrDefault(address) is { Arrival: null }) return false;
                var previous = kind == CatalogEventKind.Rename ? Current(address)?.Live : null;
                bool changed = kind switch {
                    CatalogEventKind.Replacement or CatalogEventKind.Rename => Update(data, restarted: type == "restarted"),
                    CatalogEventKind.Other => false, _ => Observe(kind, address, data)
                };
                if (previous != null && live.TryGetValue(address, out var mirror)) kind = MirrorKind(previous, mirror);
                if (!held.ContainsKey(address)) return observed(new(kind, route?.Target), changed);
                // A missing spelling can predate a pending turn started under the other spelling.
                if (route is { } buffered) TerminalHeld?.Invoke(buffered.Target);
                return false;
            default: return false; // heartbeat or additive protocol extension
        }
    }
}
