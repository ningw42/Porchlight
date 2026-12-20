using Porchlight.Core;

namespace Porchlight.Multiplexer.HerdrCore;

public sealed partial class HerdrCoreMultiplexer
{
    static TabId TabIdOf(TerminalRef target) => new($"tab/{target.MachineId}/{target.LocalId}");
    static MachineId MachineIdOf(Machine machine) => new(machine.Id);
    static SpaceId SpaceIdOf(MachineId machine, string localId) => new($"{machine.Value}/{localId}");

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
                directory.AwaitingLayout(machine, target.Session is { } id ? TargetOf(id) : null);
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

    static TerminalSessionSnapshot Session(TerminalRef target, string title, string program, string? folder, string address) =>
        new(SessionIdOf(target), new(target.MachineId), title, program, folder, address);

    static AgentSnapshot ProjectAgent(Agent agent) => new(SessionIdOf(agent.Target), agent.App,
        agent.Status switch {
            Core.AgentStatus.NeedsInput => AgentStatus.NeedsInput,
            Core.AgentStatus.Done => AgentStatus.Done,
            Core.AgentStatus.Working => AgentStatus.Working,
            Core.AgentStatus.Idle => AgentStatus.Idle,
            _ => throw new ArgumentOutOfRangeException(nameof(agent))
        }, ProjectInput(agent.RequestedInput));

    static AttentionChange ProjectChange(NotificationChange change)
    {
        var id = SessionIdOf(change.Target);
        if (change.Notification is not { } alert) return new AttentionChange.Retracted(id);
        var kind = alert.Kind switch {
            NotificationKind.NeedsInput => AttentionKind.NeedsInput,
            NotificationKind.Done => AttentionKind.Done,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        return new AttentionChange.Raised(new(id, kind, ProjectInput(alert.RequestedInput), alert.App,
            alert.MachineName, alert.SpaceName, alert.Title));
    }

    static InputRequest? ProjectInput(Core.InputRequest? request) => request switch {
        Core.InputRequest.Permission => InputRequest.Permission,
        Core.InputRequest.Question => InputRequest.Question,
        Core.InputRequest.Auth => InputRequest.Auth,
        null => null,
        _ => throw new ArgumentOutOfRangeException(nameof(request))
    };
}
