using Porchlight.Multiplexer;

namespace Porchlight.Core;

// Index one complete window revision for all decks. Opening a picker then visits
// only its entries and the origin panes that actually have results.
public sealed class BackstageCatalog
{
    readonly MultiplexerSnapshot snapshot;
    readonly ILookup<(MachineId, SpaceId?), BackstageEntry> containers;
    readonly ILookup<(MachineId, TerminalSessionId), BackstageEntry> panes;
    readonly Dictionary<(MachineId, SpaceId?), TerminalSessionId[]> paneOrder = [];

    public BackstageCatalog(MultiplexerSnapshot snapshot)
    {
        this.snapshot = snapshot;
        containers = snapshot.Backstage.ToLookup(e => (e.OriginMachineId, e.OriginSpaceId));
        panes = snapshot.Backstage.Where(e => e.OriginPaneSessionId != null)
            .ToLookup(e => (e.OriginMachineId, e.OriginPaneSessionId!.Value));
        foreach (var group in containers)
        {
            var (machine, space) = group.Key;
            if (space == null || !group.Any(e => e.OriginPaneSessionId != null)) continue;
            var tabs = snapshot.FindSpace(space.Value)!.Tabs;
            paneOrder[group.Key] = [.. tabs.SelectMany(tab => tab.Layout.Panes()).Where(id => panes.Contains((machine, id)))];
        }
    }

    IEnumerable<BackstageEntry> Entries(BackstageScope scope) => scope.AgentTarget is { } agent
        ? panes[(scope.MachineId, agent)] : containers[(scope.MachineId, scope.SpaceId)];

    public int Count(BackstageScope scope) => Entries(scope).Count();

    public BackstageProjection Project(BackstageScope scope, TerminalSessionId? selected = null)
    {
        var origins = scope.AgentTarget == null ? paneOrder.GetValueOrDefault((scope.MachineId, scope.SpaceId)) : null;
        return new(snapshot, Entries(scope), origins, selected);
    }
}
