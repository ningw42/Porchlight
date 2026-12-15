namespace Porchlight.Core;

public enum HandoffFocus { None, FromPane, FromSelection }
public sealed record TabHandoff(TerminalRef? Neighbor, HandoffFocus Focus = HandoffFocus.None, TerminalSpace? EnterSpace = null)
{
    public static TabHandoff Revoke { get; } = new(Neighbor: null);
    public static TabHandoff ReleaseViewerAndWait { get; } = new(Neighbor: null) { Pending = true };
    public bool Pending { get; private init; }
}

// One selection's lifetime, including the interval after its stream ends but before its tab disappears.
public sealed class SelectedTabExit
{
    internal TerminalRef Target { get; }
    sealed class Placement(string spaceId)
    {
        public readonly string SpaceId = spaceId;
        public volatile MachineDirectory? LastWithSpace;
    }
    volatile Placement? latest;
    bool observedEmpty; // Reader only; a recovery can be pruned again before the next repaint.
    Placement shown;
    int? slot;
    MachineDirectory? outgoingSpaceOrder;
    bool killPending, killAccepted, streamExited, paneFocused, done;
    bool follow = true;
    bool Pending => killPending || killAccepted || streamExited || slot.HasValue;

    public SelectedTabExit(TerminalRef target, string spaceId)
    {
        Target = target;
        latest = shown = new(spaceId);
    }

    (Machine? Owner, TerminalSpace? LiveSpace) Locate(MachineDirectory catalog)
    {
        var owner = catalog.Machines.FirstOrDefault(m => m.Id == Target.MachineId && m.Available);
        return (owner, owner == null ? null : catalog.StartupSpace(owner, Target.Address));
    }

    internal void RevokePlacement() => latest = null;

    // A move and removal can arrive in one frame. Retain the last live placement through removal;
    // even a move away and back gets a fresh identity.
    internal void ObservePlacement(MachineDirectory directory)
    {
        var (owner, space) = Locate(directory);
        if (owner == null) RevokePlacement();
        else if (space != null)
        {
            if (observedEmpty || latest?.SpaceId != space.Id) latest = new(space.Id);
            latest.LastWithSpace = directory;
            observedEmpty = false;
        }
        else if (latest is { } last)
        {
            bool occupied = directory.On(owner).Any(t => t.Space.Id == last.SpaceId);
            if (!occupied) observedEmpty = true;
            if (directory.SpacesFor(owner).Any(s => s.Id == last.SpaceId))
            {
                if (observedEmpty && !directory.PendingPrunes.Contains((owner.Id, last.SpaceId))) RevokePlacement();
                else last.LastWithSpace = directory;
            }
        }
    }

    public bool CreatingShell
    {
        get;
        set { field = value; SuppressFollowForCreation(); }
    }

    void SuppressFollowForCreation()
    {
        if (CreatingShell && Pending) follow = false;
    }

    public void BeginKill()
    {
        killPending = true;
        SuppressFollowForCreation();
    }
    public void KillAccepted() => killAccepted = true;
    public void KillRefused()
    {
        killPending = false;
        if (!Pending) follow = true;
    }

    public void StreamEnded(EndKind kind, bool paneFocused)
    {
        streamExited = kind == EndKind.Exited;
        SuppressFollowForCreation();
        this.paneFocused = paneFocused;
        if (!streamExited && !killAccepted) done = true;
    }

    // Search by identity, not the vacated row index: one update can remove other rows above it.
    string[] Neighbors(MachineDirectory outgoing, Machine machine)
    {
        var ids = outgoing.SpacesFor(machine).Select(s => s.Id).ToArray();
        int index = Array.IndexOf(ids, shown.SpaceId);
        return index < 0 ? [] : [.. ids.Skip(index + 1), .. ids.Take(index).Reverse()];
    }

    public TabHandoff? Reconcile(MachineDirectory catalog, MachineDirectory outgoing)
    {
        if (done) return null;
        var placement = latest;
        var (owner, liveSpace) = Locate(catalog);
        if (liveSpace != null && outgoingSpaceOrder == null)
        {
            if (Pending && (shown.SpaceId != liveSpace.Id || placement != shown)) follow = false;
            if (placement != null && placement.SpaceId == liveSpace.Id) shown = placement;
            return null;
        }
        if (owner == null || catalog.AwaitingLayout(owner))
        {
            follow = false;
            if (!streamExited && !killAccepted && outgoingSpaceOrder == null) return null;
            done = true;
            return TabHandoff.Revoke;
        }

        if (placement != shown) follow = false;
        slot ??= Array.FindIndex(outgoing.TabsInSpace(owner, shown.SpaceId), t => t.Address == Target.Address);
        SuppressFollowForCreation();
        var tabs = catalog.TabsInSpace(owner, shown.SpaceId);
        bool removed = tabs.Length == 0 && !catalog.SpacesFor(owner).Any(s => s.Id == shown.SpaceId);
        bool checking = catalog.PendingPrunes.Contains((owner.Id, shown.SpaceId));
        // The strip supplies the last displayed order; the reader can see a newer order before pruning.
        if (removed) outgoingSpaceOrder ??= outgoing;
        else if (!checking && (outgoingSpaceOrder != null || tabs.Length == 0)) follow = false;

        if (!streamExited && !killAccepted) return removed ? TabHandoff.ReleaseViewerAndWait : null;
        if (checking && follow)
        {
            outgoingSpaceOrder = catalog;
            return TabHandoff.ReleaseViewerAndWait;
        }
        done = true;
        if (!follow || slot < 0) return TabHandoff.Revoke;
        var focus = killPending || killAccepted ? HandoffFocus.FromSelection :
            paneFocused ? HandoffFocus.FromPane : HandoffFocus.None;
        if (tabs.Length != 0)
            return new(new(owner.Id, tabs[Math.Min(slot.Value, tabs.Length - 1)].Address), focus);

        var live = catalog.On(owner).ToLookup(t => t.Space.Id);
        foreach (var id in Neighbors(shown.LastWithSpace ?? outgoingSpaceOrder!, owner))
            if (live[id].FirstOrDefault() is { } terminal) return new(null, focus, terminal.Space);
        return TabHandoff.Revoke;
    }
}
