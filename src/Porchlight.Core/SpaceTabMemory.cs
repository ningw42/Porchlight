namespace Porchlight.Core;

// Owned by one viewer window. Keep IDs, not tab indexes, captions, or live attachments.
public sealed class SpaceTabMemory
{
    readonly Dictionary<(string MachineId, string SpaceId), TerminalRef> lastTab = [];

    public void Remember(TerminalSpace space, TerminalRef target) => lastTab[(target.MachineId, space.Id)] = target;

    public TerminalRef? Enter(Machine machine, TerminalSpace space, IReadOnlyList<LiveTerminal> liveTabs)
    {
        var key = (machine.Id, space.Id);
        if (liveTabs.Count == 0) { lastTab.Remove(key); return null; }
        if (lastTab.TryGetValue(key, out var target) && liveTabs.Any(t => t.Target == target)) return target;
        return lastTab[key] = liveTabs[0].Target;
    }
}
