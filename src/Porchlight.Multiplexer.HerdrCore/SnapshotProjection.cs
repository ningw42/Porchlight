namespace Porchlight.Multiplexer.HerdrCore;

public sealed partial class HerdrCoreMultiplexer
{
    static TerminalSessionId SessionIdOf(TerminalRef target) => new($"session/{target.MachineId}/{target.LocalId}");
    internal static TabId TabIdOf(TerminalRef target) => new($"tab/{target.MachineId}/{target.LocalId}");
    static MachineId MachineIdOf(Machine machine) => new(machine.Id);
    internal static SpaceId SpaceIdOf(MachineId machine, string localId) => new($"{machine.Value}/{localId}");

    internal static (string MachineId, string LocalId)? TrySpace(SpaceId id)
    {
        int slash = id.Value.IndexOf('/');
        if (slash < 1 || slash == id.Value.Length - 1) return null;
        var machine = id.Value[..slash];
        return Machine.ValidId(machine) ? (machine, id.Value[(slash + 1)..]) : null;
    }

    static MultiplexerSnapshot Project(MultiplexerSnapshot previous, CoreSession.CatalogState state, HerdrCoreLaunch launch)
    {
        var (directory, agents, create, kill, _, disowned) = state;
        var sessions = directory.Terminals.Select(t => Session(t.Target, t.Title, t.Program, t.Folder, t.Address));
        var children = directory.Backstage.Select(t => Session(t.Target, t.Title, t.Program, t.Folder, t.Address));
        var backstage = directory.Backstage.Select(t => new BackstageEntry(SessionIdOf(t.Target), MachineIdOf(t.Origin),
            t.Space == null ? null : SpaceIdOf(MachineIdOf(t.Origin), t.Space.Id), t.Root == null ? null : SessionIdOf(t.Root.Target),
            t.Parent == null ? null : SessionIdOf(t.Parent.Target)));
        var target = previous.Connection == ConnectionState.Connecting ? BindLaunch(directory, launch) : previous.Launch;
        if (target?.Machine is { } machineId)
        {
            var machine = directory.FindMachine(machineId.Value);
            bool settling = machine != null && (!target.Exact || target.Session != null) &&
                directory.AwaitingLayout(machine, target.Session is { } id ? TryTarget(id.Value, "session") : null);
            target = target with { Settling = settling };
        }
        return previous.Next(new(create, create, kill), directory.Machines.Select(ProjectMachine), sessions.Concat(children),
            backstage, agents.Select(ProjectAgent), directory.LayoutWarning, target, disowned.Select(SessionIdOf));

        MachineSnapshot ProjectMachine(Machine machine)
        {
            var id = MachineIdOf(machine);
            var tabs = directory.On(machine).ToLookup(t => t.Space.Id);
            var spaces = directory.SpacesFor(machine).Select(space => {
                var spaceId = SpaceIdOf(id, space.Id);
                return new SpaceSnapshot(spaceId, id, space.DisplayName, [.. tabs[space.Id].Select(t =>
                    new TabSnapshot(TabIdOf(t.Target), spaceId, t.Title, t.Label, new PaneNode(SessionIdOf(t.Target))))],
                    directory.PendingPrunes.Contains((machine.Id, space.Id)));
            });
            var machineState = machine.State switch {
                "connected" => MachineState.Connected,
                "connecting" => MachineState.Connecting,
                "needs_login" or "needs_update" => MachineState.NeedsAttention,
                _ => MachineState.Unavailable
            };
            return new(id, machine.DisplayName, machine.IsLocal, machineState, machine.State.Replace('_', ' '),
                machine.OfflineGuidance, [.. spaces], directory.AwaitingLayout(machine));
        }
    }

    static LaunchTarget? BindLaunch(MachineDirectory directory, HerdrCoreLaunch launch)
    {
        if (launch.Machine == null && launch.Select == null) return null;
        var alias = launch.Machine ?? LiveTerminal.AliasOf(launch.Select!);
        var machine = directory.Machines.FirstOrDefault(m => alias == null ? m.IsLocal : m.Name == alias);
        var target = machine?.ResolveAddress(launch.Select);
        return new(machine == null ? null : MachineIdOf(machine),
            target == null ? null : SessionIdOf(target), Exact: launch.Select != null);
    }

    static TerminalSessionSnapshot Session(TerminalRef target, string title, ProgramIdentity program, string? folder, string address) =>
        new(SessionIdOf(target), new(target.MachineId), title, program, folder, address);

    static AgentSnapshot ProjectAgent(Agent agent) =>
        new(SessionIdOf(agent.Target), agent.Program, agent.Status, agent.RequestedInput);

    static AttentionChange ProjectChange(KeyValuePair<TerminalRef, AgentLedger.Arrival?> change)
    {
        var id = SessionIdOf(change.Key);
        if (change.Value is not { } arrival) return new AttentionChange.Retracted(id);
        var terminal = arrival.Terminal;
        return new AttentionChange.Raised(new(id, arrival.Kind, terminal.Report.Kind, terminal.Program,
            arrival.Machine.DisplayName, terminal.Space.DisplayName, terminal.Title));
    }
}
