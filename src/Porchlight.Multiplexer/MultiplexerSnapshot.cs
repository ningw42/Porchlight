using System.Collections.Immutable;

namespace Porchlight.Multiplexer;

public enum ConnectionState { Connecting, Connected, Ended }

public sealed class MultiplexerSnapshot
{
    readonly Dictionary<MachineId, MachineSnapshot> machinesById = [];
    readonly Dictionary<SpaceId, SpaceSnapshot> spacesById = [];
    readonly Dictionary<TabId, TabSnapshot> tabsById = [];
    readonly Dictionary<TerminalSessionId, PanePlacement> placements = [];
    readonly Dictionary<TerminalSessionId, BackstageEntry> backstageById;

    readonly HashSet<TerminalSessionId>? disowned;

    public static MultiplexerSnapshot Connecting(long revision, string? status = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(revision, long.MaxValue);
        return new(revision, ConnectionState.Connecting, status);
    }

    public static MultiplexerSnapshot Ended(string status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        return new(long.MaxValue, ConnectionState.Ended, status);
    }

    MultiplexerSnapshot(long revision, ConnectionState connection, string? status)
    {
        Revision = revision;
        Connection = connection;
        Status = status;
        Machines = [];
        Sessions = ImmutableDictionary<TerminalSessionId, TerminalSessionSnapshot>.Empty;
        Backstage = [];
        backstageById = [];
        Agents = [];
    }

    public ConnectionState Connection { get; }
    public string? Status { get; }
    public LaunchTarget? Launch { get; }
    public long Revision { get; }
    public MultiplexerCapabilities Capabilities { get; }
    public ImmutableArray<MachineSnapshot> Machines { get; }
    public IReadOnlyDictionary<TerminalSessionId, TerminalSessionSnapshot> Sessions { get; }
    public ImmutableArray<BackstageEntry> Backstage { get; }
    public ImmutableArray<AgentSnapshot> Agents { get; }
    public string? DiagnosticWarning { get; }
    public ImmutableArray<TerminalSessionId> DisownedSessions { get; } = [];

    public bool IsDisowned(TerminalSessionId id) => disowned?.Contains(id) == true;

    public MachineSnapshot? FindMachine(MachineId id) => machinesById.GetValueOrDefault(id);
    public SpaceSnapshot? FindSpace(SpaceId id) => spacesById.GetValueOrDefault(id);
    public TabSnapshot? FindTab(TabId id) => tabsById.GetValueOrDefault(id);
    public TerminalSessionSnapshot? FindSession(TerminalSessionId id) => Sessions.GetValueOrDefault(id);
    public BackstageEntry? FindBackstage(TerminalSessionId id) => backstageById.GetValueOrDefault(id);
    public PanePlacement? FindPlacement(TerminalSessionId id) => placements.GetValueOrDefault(id);

    public MultiplexerSnapshot(long revision, MultiplexerCapabilities capabilities, IEnumerable<MachineSnapshot> machines,
        IEnumerable<TerminalSessionSnapshot> sessions, IEnumerable<BackstageEntry> backstage, IEnumerable<AgentSnapshot> agents,
        string? diagnosticWarning = null, LaunchTarget? launch = null, IEnumerable<TerminalSessionId>? disownedSessions = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(revision, long.MaxValue);
        if (launch is { Session: not null } && (launch.Machine == null || !launch.Exact) ||
            launch is { Machine: null, Settling: true })
            throw new ArgumentException("Invalid launch target.", nameof(launch));
        if (launch?.Machine is { } machine) Identifier.Require(machine.Value);
        if (launch?.Session is { } target) Identifier.Require(target.Value);
        Launch = launch;
        Revision = revision;
        Connection = ConnectionState.Connected;
        Capabilities = capabilities;
        Machines = [.. machines];
        Sessions = sessions.ToDictionary(s => s.Id).AsReadOnly();
        Backstage = [.. backstage];
        backstageById = Backstage.ToDictionary(b => b.SessionId);
        Agents = [.. agents];
        DiagnosticWarning = diagnosticWarning;
        if (disownedSessions != null) DisownedSessions = [.. disownedSessions];
        if (!DisownedSessions.IsEmpty)
        {
            disowned = [];
            foreach (var id in DisownedSessions)
                if (id == default || Sessions.ContainsKey(id) || !disowned.Add(id))
                    throw new ArgumentException("Disowned sessions must be distinct, valid and absent from the catalog.", nameof(disownedSessions));
        }
        IndexHierarchy();
        foreach (var session in Sessions.Values)
        {
            Identifier.Require(session.Id.Value);
            if (FindMachine(session.ExecutionMachineId)?.State != MachineState.Connected)
                throw new ArgumentException("Session requires a connected execution machine.");
        }
        ValidateBackstage();
        ValidateAgents();
        if (Sessions.Count != placements.Count + Backstage.Length)
            throw new ArgumentException("Every session must occupy a pane or be in Backstage.");
    }

    public MultiplexerSnapshot Next(MultiplexerCapabilities capabilities, IEnumerable<MachineSnapshot> machines,
        IEnumerable<TerminalSessionSnapshot> sessions, IEnumerable<BackstageEntry> backstage, IEnumerable<AgentSnapshot> agents,
        string? diagnosticWarning = null, LaunchTarget? launch = null, IEnumerable<TerminalSessionId>? disownedSessions = null)
    {
        if (Revision >= long.MaxValue - 1) throw new InvalidOperationException("No live revision remains.");
        long next = Revision + 1;
        return new(next, capabilities, machines.Select(Stamp), sessions, backstage, agents, diagnosticWarning, launch, disownedSessions);

        MachineSnapshot Stamp(MachineSnapshot machine)
        {
            if (FindMachine(machine.Id) is not { } old)
                return machine with { AddedRevision = next, DroppedRevision = 0 };
            bool dropped = old.State == MachineState.Connected && machine.State != MachineState.Connected;
            return machine with { AddedRevision = old.AddedRevision, DroppedRevision = dropped ? next : old.DroppedRevision };
        }
    }

    void ValidateAgents()
    {
        var seen = new HashSet<TerminalSessionId>();
        foreach (var agent in Agents)
        {
            if (!placements.ContainsKey(agent.SessionId) || !seen.Add(agent.SessionId))
                throw new ArgumentException("Agents require distinct placed sessions.");
            if (!Enum.IsDefined(agent.Status) || agent.RequestedInput is { } request &&
                (agent.Status != AgentStatus.NeedsInput || !Enum.IsDefined(request)))
                throw new ArgumentException("Invalid agent status or input request.");
        }
    }

    void ValidateBackstage()
    {
        var checkedIds = new HashSet<TerminalSessionId>();
        var path = new HashSet<TerminalSessionId>();
        foreach (var entry in Backstage)
        {
            if (!Sessions.ContainsKey(entry.SessionId) || placements.ContainsKey(entry.SessionId))
                throw new ArgumentException("Backstage requires a live, unplaced session.");
            if (FindMachine(entry.OriginMachineId)?.State != MachineState.Connected ||
                entry.OriginSpaceId is { } space && FindSpace(space)?.MachineId != entry.OriginMachineId ||
                entry.OriginPaneSessionId is { } pane && (entry.OriginSpaceId == null || FindPlacement(pane)?.Space.Id != entry.OriginSpaceId))
                throw new ArgumentException("Invalid Backstage origin.");

            // Parents can follow their children. Check each link once, without recursive descent.
            path.Clear();
            var current = entry;
            while (!checkedIds.Contains(current.SessionId) && current.ParentSessionId is { } id)
            {
                if (!path.Add(current.SessionId)) throw new ArgumentException("Cyclic Backstage lineage.");
                current = FindBackstage(id) ?? throw new ArgumentException("Missing Backstage parent.");
                if (current.OriginMachineId != entry.OriginMachineId || current.OriginSpaceId != entry.OriginSpaceId)
                    throw new ArgumentException("Backstage parent belongs to another container.");
            }
            checkedIds.UnionWith(path);
        }
    }

    void IndexHierarchy()
    {
        foreach (var machine in Machines)
        {
            Identifier.Require(machine.Id.Value);
            machinesById.Add(machine.Id, machine);
            if (!Enum.IsDefined(machine.State) || machine.Spaces.IsDefault ||
                machine.State != MachineState.Connected && (!machine.Spaces.IsEmpty || machine.Settling))
                throw new ArgumentException("Only connected machines can own spaces or be settling.");
            foreach (var space in machine.Spaces)
            {
                Identifier.Require(space.Id.Value);
                spacesById.Add(space.Id, space);
                if (space.MachineId != machine.Id || space.Tabs.IsDefault)
                    throw new ArgumentException("Invalid space or owning machine.");
                if (space.Settling && !space.Tabs.IsEmpty)
                    throw new ArgumentException("Only empty spaces can be settling.");
                foreach (var tab in space.Tabs)
                {
                    Identifier.Require(tab.Id.Value);
                    tabsById.Add(tab.Id, tab);
                    if (tab.SpaceId != space.Id) throw new ArgumentException("Tab belongs to another space.");
                    IndexLayout(machine, space, tab);
                }
            }
        }
    }

    void IndexLayout(MachineSnapshot machine, SpaceSnapshot space, TabSnapshot tab)
    {
        ArgumentNullException.ThrowIfNull(tab.Layout);
        foreach (var node in tab.Layout.Nodes())
        {
            if (node is SplitNode split)
            {
                if (!Enum.IsDefined(split.Direction) || split.Ratio is not (> 0 and < 1))
                    throw new ArgumentException("A split requires a direction and a first share strictly between zero and one.");
            }
            else if (node is PaneNode pane)
            {
                var session = FindSession(pane.SessionId) ?? throw new ArgumentException("Pane session not found.");
                placements.Add(pane.SessionId, new(machine, space, tab, session));
            }
            else throw new ArgumentException("Every layout and split child must be a pane or split.");
        }
    }
}
