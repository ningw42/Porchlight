using Porchlight.Core;
using static Porchlight.Multiplexer.HerdrCore.HerdrCoreMultiplexer;

namespace Porchlight.Multiplexer.HerdrCore;

internal static class SnapshotProjection
{
    public static MultiplexerSnapshot Project(long revision, CoreSession.CatalogState state)
    {
        var (directory, agents, create, kill) = state;
        var sessions = directory.Terminals.Select(t => Session(t.Target, t.Title, t.Program, t.Folder, t.Address));
        var children = directory.Backstage.Select(t => Session(t.Target, t.Title, t.Program, t.Folder, t.Address));
        var backstage = directory.Backstage.Select(t => new BackstageEntry(SessionIdOf(t.Target), MachineIdOf(t.Origin),
            t.Space == null ? null : SpaceIdOf(t.Origin, t.Space), t.Root == null ? null : SessionIdOf(t.Root.Target),
            t.Parent == null ? null : SessionIdOf(t.Parent.Target)));
        return new(revision, new(create, create, kill), directory.Machines.Select(ProjectMachine), sessions.Concat(children),
            backstage, agents.Select(ProjectAgent), directory.LayoutWarning);

        MachineSnapshot ProjectMachine(Machine machine)
        {
            var id = MachineIdOf(machine);
            var tabs = directory.On(machine).ToLookup(t => t.Space.Id);
            var spaces = directory.SpacesFor(machine).Select(space => {
                var spaceId = SpaceIdOf(machine, space);
                return new SpaceSnapshot(spaceId, id, space.DisplayName, [.. tabs[space.Id].Select(t =>
                    new TabSnapshot(TabIdOf(t.Target), spaceId, t.Title, t.Label, new PaneNode(SessionIdOf(t.Target))))]);
            });
            var machineState = machine.State switch {
                "connected" => MachineState.Connected,
                "connecting" => MachineState.Connecting,
                "needs_login" or "needs_update" => MachineState.NeedsAttention,
                _ => MachineState.Unavailable
            };
            return new(id, machine.DisplayName, machine.IsLocal, machineState, machine.State.Replace('_', ' '),
                machine.OfflineGuidance, [.. spaces]);
        }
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
        }, agent.RequestedInput switch {
            Core.InputRequest.Permission => InputRequest.Permission,
            Core.InputRequest.Question => InputRequest.Question,
            Core.InputRequest.Auth => InputRequest.Auth,
            null => null,
            _ => throw new ArgumentOutOfRangeException(nameof(agent))
        });
}
