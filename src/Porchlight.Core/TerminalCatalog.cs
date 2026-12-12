using System.Text.Json;

namespace Porchlight.Core;

public sealed record LiveTerminal(string Address, string? Name)
{
    internal string? Folder { get; init; }
    internal string? TabId { get; init; }
    internal AgentReport Report { get; init; } = new();
    internal string Program { get; init; } = "";
    public TerminalSpace Space { get; init; } = TerminalSpace.Unassigned;
    public string Title { get; init; } = Name ?? Address;
    // The compact header is just Title. Details/automation also disambiguate identical captions.
    public string Label => Name == null || Name == Title ? $"{Address} · {Title}" : $"{Address} · {Name} · {Title}";
    // The gateway mirrors tN (local) and alias/tN (directly configured machine).
    public string? MachineAlias => AliasOf(Address);
    internal static string? AliasOf(string address) => address.IndexOf('/') is >= 0 and var slash ? address[..slash] : null;
    public override string ToString() => Label;
    internal static bool IsAddress(string? address)
    {
        if (IsLocal(address)) return true;
        int slash = address?.IndexOf('/') ?? -1;
        return slash > 0 && MachineDirectory.ValidAlias(address![..slash]) && IsLocal(address[(slash + 1)..]);
    }
    // HerdR Core's id_shaped: t1..t9, then t10..t1z, etc. No vowels or lowercase L.
    const string IdAlphabet = "0123456789bcdfghjkmnpqrstvwxyz";
    internal static bool IsLocal(string? id) => id is { Length: >= 2 } && id[0] == 't' && id[1] is >= '1' and <= '9' &&
        id.AsSpan(2).IndexOfAnyExcept(IdAlphabet) < 0;
}

// Single reader. Derive names and allowlist structured status at ingestion, never retain command lines or report text.
internal enum CatalogEventKind { Other, Resync, Replacement, Status, Labels, Turn, Foreground, Title, Removal }
internal readonly record struct CatalogEvent(CatalogEventKind Kind, string? Address);

internal sealed class TerminalCatalog(string? viewerHome = null, ProgramNames? programNames = null)
{
    readonly string home = viewerHome ?? ViewerHome();
    readonly ProgramNames programs = programNames ?? ProgramNames.Load();
    static string ViewerHome()
    {
        var userHome = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        if (!string.IsNullOrEmpty(userHome)) return userHome;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length != 0 ? profile : "/";
    }

    sealed record Entry(LiveTerminal Terminal, ulong FirstSeen, string? LaunchFolder, string? ForegroundFolder,
        ProgramName Launch, ProgramName? Foreground, ProgramName? Agent, string? TitleCandidate)
    {
        public string? Folder => ForegroundFolder ?? LaunchFolder;
        ProgramName Program => Agent ?? Foreground ?? Launch;
        public LiveTerminal Describe(TerminalSpace space, string? stored) => Terminal with {
            Space = space, Folder = Folder, Program = Program.Name, Title = TabTitles.Format(Terminal.Address, stored, Program, Agent != null, TitleCandidate)
        };
    }
    readonly Dictionary<string, Entry> live = new(StringComparer.Ordinal);
    readonly MemoryStream partial = new();
    ulong seq;
    public event Action<string?>? TerminalChanged;
    public event Action<string?>? DocumentChanged;
    public event Action? DocumentsMissed;

    public MachineDirectory Directory(IReadOnlyList<HerdMachine> machines, IReadOnlyDictionary<string, SpaceLayout>? layouts = null,
        Func<HerdMachine, string, string?>? checkoutTop = null, string? layoutWarning = null)
    {
        var visible = new List<LiveTerminal>();
        var layoutSpaces = new Dictionary<string, TerminalSpace[]>();
        var byMachine = live.Values.ToLookup(e => e.Terminal.MachineAlias, StringComparer.Ordinal);
        foreach (var machine in machines.Where(m => m.Available))
        {
            var terminals = byMachine[machine.RouteAlias];
            var saved = layouts?.GetValueOrDefault(machine.Id);
            var layout = saved ?? new SpaceLayout();
            string? CheckoutFolder(string? cwd) => cwd == null || machine.IsLocal && cwd == home ? cwd : checkoutTop?.Invoke(machine, cwd) ?? cwd;
            var names = layout.NameSpaces(address => CheckoutFolder(PaneFolder(machine, address)), home);
            if (saved != null) layoutSpaces[machine.Id] = layout.OrderedIds.Select(id => names[id]).ToArray();

            var tabs = terminals.Select(entry => (Entry: entry, Place: layout.Locate(entry.Terminal)))
                .OrderBy(t => t.Place.Order).ThenBy(t => t.Entry.FirstSeen)
                // The machine prefix is constant here: length then ordinal is the core's numeric ID order.
                .ThenBy(t => t.Entry.Terminal.Address.Length).ThenBy(t => t.Entry.Terminal.Address, StringComparer.Ordinal).ToArray();
            foreach (var group in tabs.GroupBy(t => t.Place.SpaceId))
            {
                if (group.Key is not { } id || names.ContainsKey(id)) continue;
                var first = group.First().Entry;
                names.Add(id, new(id, SpaceLayout.FolderName(CheckoutFolder(first.Folder) ?? "", home)));
            }
            foreach (var (entry, place) in tabs)
                visible.Add(entry.Describe(place.SpaceId is { } id ? names[id] : TerminalSpace.Unassigned, place.StoredName));
        }
        return new(machines, visible.AsReadOnly()) { LayoutSpaces = layoutSpaces, ExpectsLayouts = layouts != null, LayoutWarning = layoutWarning };
    }

    string? PaneFolder(HerdMachine machine, string address)
    {
        // Join a document only to its owning machine. Some gateways have already qualified the address.
        if (LiveTerminal.IsLocal(address)) address = machine.AddressOf(address);
        else if (machine.IsLocal || !address.StartsWith(machine.Name + "/", StringComparison.Ordinal)) return null;
        return live.GetValueOrDefault(address)?.Folder;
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
        if (t.GetProperty("state").GetString() != "live" || (t.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String))
            return live.Remove(id!);
        t.TryGetProperty("labels", out var labels);
        var (space, tabId) = ReadLabels(labels);
        var item = new LiveTerminal(id!, SpaceLayout.Text(t, "name")) { Space = space, TabId = tabId,
            Report = ReadStatus(t, new(Turn: SpaceLayout.Number(t, "turn") ?? 0, Parent: SpaceLayout.Text(t, "parent"), Seen: Seen(labels))) };
        t.TryGetProperty("foreground", out var fg);
        var firstSeen = live.GetValueOrDefault(id!)?.FirstSeen ?? previous?.GetValueOrDefault(id!, seq) ?? seq;
        var entry = new Entry(item, firstSeen, Folder(t), Folder(fg), programs.FromArgv(t) ?? programs.Shell, programs.FromArgv(fg),
            Agent(t), TabTitles.Candidate(SpaceLayout.Text(t, "title")));
        if (live.GetValueOrDefault(id!) == entry) return false;
        live[id!] = entry;
        return true;
    }

    static string? Folder(JsonElement record) => record.ValueKind == JsonValueKind.Object &&
        record.TryGetProperty("cwd", out var cwd) && cwd.ValueKind == JsonValueKind.String ? cwd.GetString() : null;

    static ulong? Seen(JsonElement labels) => ulong.TryParse(SpaceLayout.Text(labels, "herdr.seen"),
        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;

    static AgentReport ReadStatus(JsonElement data, AgentReport prior)
    {
        data.TryGetProperty("status", out var status);
        AgentStatus? state = SpaceLayout.Text(status, "state") switch {
            "blocked" or "error" => AgentStatus.NeedsInput, "working" => AgentStatus.Working,
            "done" or "idle" => AgentStatus.Idle, _ => null // Done is a non-busy turn that hasn't been seen.
        };
        return prior with { State = state, StatusMs = SpaceLayout.Number(data, "status_ms"),
            Kind = state != AgentStatus.NeedsInput ? null : SpaceLayout.Text(status, "kind") switch {
                "permission" => InputRequest.Permission, "question" => InputRequest.Question, "auth" => InputRequest.Auth, _ => null
            } };
    }

    ProgramName? Agent(JsonElement data) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty("status", out var status) &&
        SpaceLayout.Text(status, "app") is { } app ? programs.Agent(app) : null;

    bool Observe(CatalogEventKind kind, string address, JsonElement data)
    {
        if (!live.TryGetValue(address, out var prior)) return false;
        var updated = kind switch {
            CatalogEventKind.Foreground => prior with { ForegroundFolder = Folder(data), Foreground = programs.FromArgv(data) },
            CatalogEventKind.Status => prior with { Agent = Agent(data), Terminal = prior.Terminal with { Report = ReadStatus(data, prior.Terminal.Report) } },
            CatalogEventKind.Turn when SpaceLayout.Number(data, "turn") is { } turn => prior with {
                Terminal = prior.Terminal with { Report = prior.Terminal.Report with { Turn = turn } } },
            CatalogEventKind.Title => prior with { TitleCandidate = TabTitles.Candidate(SpaceLayout.Text(data, "title")) },
            _ => prior
        };
        if (updated == prior) return false;
        live[address] = updated;
        // Keep hidden observations for later (e.g. the agent clears its status); don't redraw for them.
        return updated.Terminal != prior.Terminal || updated.Folder != prior.Folder || updated.Agent != prior.Agent ||
            (updated.Agent == null ? updated.Foreground != prior.Foreground : updated.TitleCandidate != prior.TitleCandidate);
    }

    static (TerminalSpace Space, string? TabId) ReadLabels(JsonElement labels) =>
        (TerminalSpace.FromLabel(SpaceLayout.Text(labels, "herdr.space")), SpaceLayout.Text(labels, "herdr.tab"));

    bool Relabel(string address, JsonElement data)
    {
        if (!live.TryGetValue(address, out var prior) || !data.TryGetProperty("labels", out var labels) ||
            labels.ValueKind != JsonValueKind.Object) return false;
        var (space, tabId) = ReadLabels(labels); // The event replaces the entire label map.
        var terminal = prior.Terminal with { Space = space, TabId = tabId, Report = prior.Terminal.Report with { Seen = Seen(labels) } };
        if (terminal == prior.Terminal) return false;
        live[address] = prior with { Terminal = terminal };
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
                    if (SpaceLayout.Text(p.GetProperty("data"), "name") == "herdr-app")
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
                    "created" or "restarted" when SpaceLayout.Text(data, "address") == address => CatalogEventKind.Replacement,
                    "removed" or "finished" or "lost" => CatalogEventKind.Removal, _ => CatalogEventKind.Other
                };
                if (kind is CatalogEventKind.Status or CatalogEventKind.Turn or CatalogEventKind.Labels && data.ValueKind != JsonValueKind.Object)
                    return false;
                bool changed = kind switch {
                    CatalogEventKind.Labels => Relabel(address, data), CatalogEventKind.Replacement => Update(data),
                    CatalogEventKind.Removal => live.Remove(address), CatalogEventKind.Other => false, _ => Observe(kind, address, data)
                };
                if (changed) TerminalChanged?.Invoke(LiveTerminal.AliasOf(address));
                return observed?.Invoke(new(kind, address), changed) ?? changed;
            default: return false; // heartbeat or additive protocol extension
        }
    }
}
