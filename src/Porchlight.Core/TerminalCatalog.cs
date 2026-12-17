using System.Text.Json;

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
        IsLocalMachine = machine.IsLocal;
        Title = name ?? Address;
    }

    public TerminalRef Target { get; }
    public string Address { get; }
    public string? Name { get; }
    public TerminalSpace Space { get; }
    internal bool IsLocalMachine { get; }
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
internal enum CatalogEventKind { Other, Resync, Replacement, Status, Labels, Turn, Foreground, Title, Removal }
internal readonly record struct CatalogEvent(CatalogEventKind Kind, string? Address);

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
        ulong FirstSeen, ulong RecordSeq, string? LaunchFolder, string? ForegroundFolder,
        ProgramName Launch, ProgramName? Foreground, ProgramName? Agent, string? TitleCandidate)
    {
        public string? Folder => ForegroundFolder ?? LaunchFolder;
        public ProgramName Program => Agent ?? Foreground ?? Launch;
        public (string? SpaceId, int Order) Placement(SpaceLayout layout) => layout.Locate(LiveTerminal.LocalIdOf(Address), SpaceLabel);
        public string Title => TabTitles.Format(Address, Name, Program, Agent != null, TitleCandidate);
        public LiveTerminal Describe(Machine machine, TerminalSpace space) => new(machine, LiveTerminal.LocalIdOf(Address), Name, space) {
            Report = Report, Folder = Folder, Program = Program.Name, Title = Title
        };
    }
    readonly Dictionary<string, Entry> live = new(StringComparer.Ordinal);
    readonly MemoryStream partial = new();
    ulong seq;
    public ulong Sequence => seq;
    public event Action<string?>? DocumentChanged;
    public event Action? DocumentsMissed;

    public MachineDirectory Directory(IReadOnlyList<Machine> machines, IReadOnlyDictionary<string, SpaceLayout>? layouts = null,
        Func<Machine, string, string?>? checkoutTop = null, string? layoutWarning = null,
        IReadOnlySet<(string MachineId, string SpaceId)>? pendingPrunes = null)
    {
        var visible = new List<LiveTerminal>();
        var layoutSpaces = new Dictionary<string, TerminalSpace[]>();
        var byMachine = live.Values.ToLookup(e => LiveTerminal.AliasOf(e.Address), StringComparer.Ordinal);
        foreach (var machine in machines.Where(m => m.Available))
        {
            var terminals = byMachine[machine.RouteAlias];
            var saved = layouts?.GetValueOrDefault(machine.Id);
            var layout = saved ?? new SpaceLayout();
            string? CheckoutFolder(string? cwd) => cwd == null || machine.IsLocal && cwd == home ? cwd : checkoutTop?.Invoke(machine, cwd) ?? cwd;
            var names = new Dictionary<string, TerminalSpace>(StringComparer.Ordinal);

            var tabs = terminals.Where(e => !IsChild(e.Address)).Select(entry => (Entry: entry, Place: entry.Placement(layout)))
                .OrderBy(t => t.Place.Order).ThenBy(t => t.Entry.FirstSeen)
                // The machine prefix is constant here: length then ordinal is the core's numeric ID order.
                .ThenBy(t => t.Entry.Address.Length).ThenBy(t => t.Entry.Address, StringComparer.Ordinal).ToArray();
            foreach (var (entry, place) in tabs)
            {
                if (place.SpaceId is not { } id) continue;
                if (!names.TryGetValue(id, out var space))
                    names[id] = space = layout.DescribeSpace(id, CheckoutFolder(entry.Folder), home);
                visible.Add(entry.Describe(machine, space));
            }
            if (saved != null) layoutSpaces[machine.Id] = layout.OrderedIds
                .Select(id => names.GetValueOrDefault(id) ?? layout.DescribeSpace(id, null, home)).ToArray();
        }
        var directory = new MachineDirectory(machines, visible.AsReadOnly()) {
            LayoutSpaces = layoutSpaces, ExpectsLayouts = layouts != null, LayoutWarning = layoutWarning,
            PendingPrunes = pendingPrunes ?? new HashSet<(string, string)>()
        };
        directory.Backstage = ProjectBackstage(directory, layouts);
        return directory;
    }

    public bool IsLive(string address) => live.ContainsKey(address);

    public void RetireRoute(Machine retired, ulong confirmedThrough)
    {
        // A replacement's full records can beat machine.list, even at the same addresses.
        foreach (var (address, entry) in live)
            if (entry.RecordSeq <= confirmedThrough && LiveTerminal.AliasOf(address) == retired.Name) live.Remove(address);
        foreach (var (address, edge) in lineage)
        {
            if (LiveTerminal.AliasOf(address) == retired.Name)
            {
                // Even a newer full record may have been projected through the old layout.
                edge.SavedSpace = null;
                if (edge.Sequence <= confirmedThrough) lineage.Remove(address);
            }
            else if (edge.Sequence <= confirmedThrough && edge.Parent is { } parent &&
                LiveTerminal.AliasOf(parent) is { } prefix && (prefix == retired.Name || prefix == retired.Id))
            {
                // A local descendant must not silently acquire a different machine's parent.
                lineage[address] = edge with { Parent = "" };
            }
        }
    }

    public void Snapshot(JsonElement p)
    {
        seq = p.GetProperty("seq").GetUInt64();
        var previous = live.ToDictionary(kv => kv.Key, kv => kv.Value.FirstSeen, StringComparer.Ordinal);
        live.Clear();
        foreach (var t in p.GetProperty("terminals").EnumerateArray()) Update(t, previous);
    }

    bool Update(JsonElement t, Dictionary<string, ulong>? previous = null)
    {
        var id = t.GetProperty("address").GetString();
        if (!LiveTerminal.IsAddress(id)) return false;
        t.TryGetProperty("labels", out var labels);
        var label = Wire.Text(labels, LiveTerminal.SpaceLabel);
        // A malformed non-null parent cannot turn a labelled descendant into a root.
        var parent = t.TryGetProperty("parent", out var field) && field.ValueKind != JsonValueKind.Null
            ? Wire.Text(t, "parent") ?? "" : null;
        var state = t.GetProperty("state").GetString();
        if (state is not ("live" or "finished")) return live.Remove(id!);
        var prior = lineage.GetValueOrDefault(id!);
        lineage[id!] = new(parent, label, seq) { SavedSpace = prior?.SavedSpace };
        if (state != "live" || t.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
            return live.Remove(id!) || prior == null || prior.Parent != parent || prior.Label != label;
        var report = ReadStatus(t, new(Turn: Wire.Number(t, "turn") ?? 0, Seen: Seen(labels)));
        t.TryGetProperty("foreground", out var fg);
        var firstSeen = live.GetValueOrDefault(id!)?.FirstSeen ?? previous?.GetValueOrDefault(id!, seq) ?? seq;
        var entry = new Entry(id!, Wire.Text(t, "name"), label, report, firstSeen, seq,
            Folder(t), Folder(fg), programs.FromArgv(t) ?? programs.Shell, programs.FromArgv(fg), Agent(t), TabTitles.Candidate(Wire.Text(t, "title")));
        if (live.GetValueOrDefault(id!) == entry) return false;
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
        if (!live.TryGetValue(address, out var prior)) return false;
        var updated = kind switch {
            CatalogEventKind.Foreground => prior with { ForegroundFolder = Folder(data), Foreground = programs.FromArgv(data) },
            CatalogEventKind.Status => prior with { Agent = Agent(data), Report = ReadStatus(data, prior.Report) },
            CatalogEventKind.Turn when Wire.Number(data, "turn") is { } turn => prior with {
                Report = prior.Report with { Turn = turn } },
            CatalogEventKind.Title => prior with { TitleCandidate = TabTitles.Candidate(Wire.Text(data, "title")) },
            _ => prior
        };
        if (updated == prior) return false;
        live[address] = updated;
        // Keep hidden observations for later (e.g. the agent clears its status); don't redraw for them.
        return updated.Report != prior.Report || updated.Folder != prior.Folder || updated.Agent != prior.Agent ||
            (updated.Agent == null ? updated.Foreground != prior.Foreground : updated.TitleCandidate != prior.TitleCandidate);
    }

    bool Relabel(string address, JsonElement data)
    {
        if (!live.TryGetValue(address, out var prior) || !data.TryGetProperty("labels", out var labels) ||
            labels.ValueKind != JsonValueKind.Object) return false;
        var updated = prior with { SpaceLabel = Wire.Text(labels, LiveTerminal.SpaceLabel), Report = prior.Report with { Seen = Seen(labels) } };
        if (updated == prior) return false;
        live[address] = updated;
        lineage[address] = lineage[address] with { Label = updated.SpaceLabel };
        return true;
    }

    public bool Consume(ReadOnlySpan<byte> bytes, Func<CatalogEvent, bool, bool>? observed = null)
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

    bool Apply(JsonElement msg, Func<CatalogEvent, bool, bool>? observed)
    {
        var p = msg.GetProperty("params");
        switch (msg.GetProperty("method").GetString())
        {
            case "missed":
                if (p.GetProperty("seq").GetUInt64() < seq) return false;
                Snapshot(p); DocumentsMissed?.Invoke(); return observed?.Invoke(new(CatalogEventKind.Resync, null), true) ?? true;
            case "event":
                ulong next = p.GetProperty("seq").GetUInt64();
                if (next <= seq) return false;
                seq = next;
                var type = p.GetProperty("type").GetString();
                if (type == "doc")
                {
                    if (Wire.Text(p.GetProperty("data"), "name") == LayoutDocument.Name)
                    {
                        if (!p.TryGetProperty("machine", out var origin) || origin.ValueKind == JsonValueKind.Null) DocumentChanged?.Invoke(null);
                        else if (origin.ValueKind == JsonValueKind.String && MachineDirectory.ValidAlias(origin.GetString())) DocumentChanged?.Invoke(origin.GetString());
                    }
                    return false;
                }
                if (!p.TryGetProperty("terminal", out var terminal) || terminal.GetString() is not { } address || !LiveTerminal.IsAddress(address)) return false;
                p.TryGetProperty("data", out var data);
                var kind = type switch {
                    "status" => CatalogEventKind.Status, "turn" => CatalogEventKind.Turn, "labels" => CatalogEventKind.Labels,
                    "foreground" => CatalogEventKind.Foreground, "title" => CatalogEventKind.Title,
                    "created" or "restarted" when Wire.Text(data, "address") == address => CatalogEventKind.Replacement,
                    "removed" or "finished" or "lost" => CatalogEventKind.Removal, _ => CatalogEventKind.Other
                };
                if (kind is CatalogEventKind.Status or CatalogEventKind.Turn or CatalogEventKind.Labels && data.ValueKind != JsonValueKind.Object)
                    return false;
                bool changed = kind switch {
                    CatalogEventKind.Labels => Relabel(address, data), CatalogEventKind.Replacement => Update(data),
                    CatalogEventKind.Removal => live.Remove(address), CatalogEventKind.Other => false, _ => Observe(kind, address, data)
                };
                return observed?.Invoke(new(kind, address), changed) ?? changed;
            default: return false; // heartbeat or additive protocol extension
        }
    }
}
