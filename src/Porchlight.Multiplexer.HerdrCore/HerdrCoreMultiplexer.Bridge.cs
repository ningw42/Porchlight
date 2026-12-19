using Porchlight.Core;

namespace Porchlight.Multiplexer.HerdrCore;

// Temporary shell bridge. Use the directory from the rendered publication, not a later CoreSession read.
public sealed partial class HerdrCoreMultiplexer
{
    // Remove in M7 with the last Core consumers.
    public (MultiplexerSnapshot Snapshot, MachineDirectory Directory, CoreSession? Session) ReadCatalog()
    {
        var current = published;
        return (current.Snapshot, current.Directory, current.Session);
    }

    // M5: remove when shell creation no longer routes through Core.
    public static Machine? FindMachine(MachineDirectory directory, MachineId id) => directory.FindMachine(id.Value);

    // M5: remove with Core space creation.
    public static TerminalSpace? FindSpace(MachineDirectory directory, SpaceId id)
    {
        int slash = id.Value.IndexOf('/');
        if (slash < 0 || directory.FindMachine(id.Value[..slash]) is not { } machine) return null;
        string localId = id.Value[(slash + 1)..];
        return directory.SpacesFor(machine).FirstOrDefault(s => s.Id == localId);
    }

    // M6: remove with the two-signal exit handoff. Space IDs can contain slashes.
    public static class ExitBridge
    {
        public static (SelectedTabExit Exit, TerminalRef Target) Create(MachineDirectory directory, TerminalSessionId pane, SpaceId space)
        {
            var target = TargetOf(pane);
            return (new(target, FindSpace(directory, space)!.Id), target);
        }

        public static (SpaceId? Space, TerminalSessionId? Pane) Destination(MachineId machine, TabHandoff handoff) =>
            (handoff.EnterSpace is { } space ? SpaceIdOf(machine, space) : null,
             handoff.Neighbor is { } target ? SessionIdOf(target) : null);
    }

    // M6: make private with the migration of selected-tab exit.
    public static TabId TabIdOf(TerminalRef target) => new($"tab/{target.MachineId}/{target.LocalId}");
    // M6: remove with Core tab close.
    public static TerminalRef TargetOf(TabId id) => Target(id.Value, "tab");

    // M7: make private with the migration of notifications.
    public static TerminalSessionId SessionIdOf(TerminalRef target) => new($"session/{target.MachineId}/{target.LocalId}");
    // M7: remove with Core watch.
    public static TerminalRef TargetOf(TerminalSessionId id) => Target(id.Value, "session");

    // M7: only the adapter knows how to decode its tokens.
    static TerminalRef Target(string token, string kind) => token.Split('/') is [var prefix, var machine, var local] && prefix == kind
        ? new(machine, local) : throw new ArgumentException("Expected a herdr-core identifier.", nameof(token));
}
