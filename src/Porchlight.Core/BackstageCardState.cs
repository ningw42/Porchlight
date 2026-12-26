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

    internal bool CanOpenAncestor(MultiplexerSnapshot snapshot, TerminalSessionId target) =>
        IsAvailable(snapshot) && Ancestors.Contains(target) && snapshot.FindBackstage(target) != null &&
        (snapshot.FindBackstage(Session.Id) is not { } live || Lineage(snapshot, live).Contains(target));

    public BackstageCardState Refresh(MultiplexerSnapshot snapshot) =>
        snapshot.FindBackstage(Session.Id) is { } live
            ? From(snapshot, live, Scope.AgentTarget) with { Exited = Exited }
            : this with { Scope = ResolveScope(snapshot, Entry, Scope.AgentTarget) };

    static BackstageScope ResolveScope(MultiplexerSnapshot snapshot, BackstageEntry entry, TerminalSessionId? agent)
    {
        var pane = entry.OriginPaneSessionId is { } id ? snapshot.FindPlacement(id) : null;
        var space = pane?.Space ?? (entry.OriginSpaceId is { } key ? snapshot.FindSpace(key) : null);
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
