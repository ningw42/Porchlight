using System.Collections.Immutable;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

// Retain the last header through trailing output and the exit banner, not the entire catalog.
public sealed record BackstageCardState(BackstageEntry Entry, TerminalSessionSnapshot Session,
    ImmutableArray<TerminalSessionId> Ancestors, BackstageScope Scope, bool Exited = false)
{
    public static BackstageCardState From(MultiplexerSnapshot snapshot, BackstageEntry entry, TerminalSessionId? agent = null) =>
        new(entry, snapshot.Sessions[entry.SessionId], [.. Lineage(snapshot, entry)],
            ResolveScope(snapshot, entry, agent));

    public bool IsAvailable(MultiplexerSnapshot snapshot) =>
        snapshot.FindMachine(Entry.OriginMachineId)?.State == MachineState.Connected &&
        snapshot.FindMachine(Session.ExecutionMachineId)?.State == MachineState.Connected;

    // Trailing output can outlive a departed session, but a new placement is not an exit.
    internal bool CanNavigateFrom(MultiplexerSnapshot snapshot) => IsAvailable(snapshot) &&
        snapshot.FindPlacement(Session.Id) == null && !snapshot.IsDisowned(Session.Id);

    internal BackstageEntry? ResolveAncestor(MultiplexerSnapshot snapshot, TerminalSessionId target)
    {
        if (!CanNavigateFrom(snapshot) || !Ancestors.Contains(target)) return null;
        if (snapshot.FindBackstage(Session.Id) is { } live && !Lineage(snapshot, live).Contains(target)) return null;
        return snapshot.FindBackstage(target);
    }

    public BackstageCardState Refresh(MultiplexerSnapshot snapshot) =>
        snapshot.FindBackstage(Session.Id) is { } live
            ? From(snapshot, live, Scope.AgentTarget) with { Exited = Exited }
            : this with { Scope = ResolveScope(snapshot, Entry, Scope.AgentTarget) };

    // A retained header can outlive the pane's placement on its original machine.
    public static PanePlacement? OriginPane(MultiplexerSnapshot snapshot, BackstageEntry entry) =>
        entry.OriginPaneSessionId is { } id && snapshot.FindPlacement(id) is { } pane &&
        pane.Machine.Id == entry.OriginMachineId ? pane : null;

    static BackstageScope ResolveScope(MultiplexerSnapshot snapshot, BackstageEntry entry, TerminalSessionId? agent)
    {
        var pane = OriginPane(snapshot, entry);
        var space = pane?.Space ?? (entry.OriginSpaceId is { } key ? snapshot.FindSpace(key) : null);
        if (space?.MachineId != entry.OriginMachineId) space = null;
        if (pane == null || pane.Session.Id != agent || !snapshot.Agents.Any(a => a.SessionId == agent)) agent = null;
        return new(entry.OriginMachineId, space?.Id, agent);
    }

    public static IEnumerable<TerminalSessionId> Lineage(MultiplexerSnapshot snapshot, BackstageEntry entry)
    {
        var path = new Stack<TerminalSessionId>();
        while (entry.ParentSessionId is { } parent)
        {
            path.Push(parent);
            entry = snapshot.FindBackstage(parent)!;
        }
        return path;
    }
}
