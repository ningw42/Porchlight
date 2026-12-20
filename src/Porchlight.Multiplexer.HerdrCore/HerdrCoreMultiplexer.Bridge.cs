using Porchlight.Core;

namespace Porchlight.Multiplexer.HerdrCore;

// Temporary bridge for watches and notifications.
public sealed partial class HerdrCoreMultiplexer
{
    // Remove in M7 with the last Core consumers.
    public (MultiplexerSnapshot Snapshot, MachineDirectory Directory, CoreSession? Session) ReadCatalog()
    {
        var current = published;
        return (current.Snapshot, current.Directory, current.Session);
    }

    // M7: make private with the migration of notifications.
    public static TerminalSessionId SessionIdOf(TerminalRef target) => new($"session/{target.MachineId}/{target.LocalId}");
    // M7: remove with Core watch.
    public static TerminalRef TargetOf(TerminalSessionId id) => TryTarget(id.Value, "session") ??
        throw new ArgumentException("Expected a herdr-core identifier.", nameof(id));
}
