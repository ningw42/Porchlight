namespace Porchlight.Core;

public enum HandoffFocus { None, FromPane, FromSelection }
public sealed record TabHandoff(TerminalRef? Neighbor, HandoffFocus Focus = HandoffFocus.None)
{
    public static TabHandoff Revoke { get; } = new(null, HandoffFocus.None);
}

// One selection's lifetime, including the interval after its stream ends but before its tab disappears.
public sealed class SelectedTabExit
{
    readonly TerminalRef target;
    sealed class Placement(string spaceId) { public readonly string SpaceId = spaceId; }
    volatile Placement? latest;
    Placement shown;
    int? slot;
    bool killPending, killAccepted, streamExited, paneFocused, done;
    bool follow = true;
    bool Pending => killPending || killAccepted || streamExited || slot.HasValue;

    public SelectedTabExit(TerminalRef target, string spaceId)
    {
        this.target = target;
        latest = shown = new(spaceId);
    }

    (Machine? Owner, TerminalSpace? LiveSpace) Locate(MachineDirectory catalog)
    {
        var owner = catalog.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
        return (owner, owner == null ? null : catalog.StartupSpace(owner, target.Address));
    }

    // A move and removal can arrive in one frame. Retain the last live placement through removal;
    // even a move away and back gets a fresh identity.
    internal void ObservePlacement(MachineDirectory catalog, TerminalCatalog? live = null)
    {
        var (owner, space) = Locate(catalog);
        // Losing ownership of a running tab isn't an exit, even if a kill was accepted.
        if (owner == null || space == null && live?.IsLive(target.Address) == true) latest = null;
        else if (space != null && (latest is not { } last || last.SpaceId != space.Id))
            latest = new(space.Id);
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

    // Observe the outgoing strip before publishing the new one; subsequent refreshes have lost the slot.
    public TabHandoff? Reconcile(MachineDirectory catalog, IEnumerable<TerminalRef> outgoing)
    {
        if (done) return null;
        var placement = latest;
        var (owner, liveSpace) = Locate(catalog);
        if (liveSpace != null)
        {
            if (Pending && (shown.SpaceId != liveSpace.Id || placement != shown)) follow = false;
            if (placement != null && placement.SpaceId == liveSpace.Id) shown = placement;
            return null;
        }
        slot ??= outgoing.ToList().IndexOf(target);
        SuppressFollowForCreation();
        if (owner == null || placement != shown) follow = false;
        if (!streamExited && !killAccepted) return null;
        done = true;
        if (!follow || owner == null || slot < 0) return TabHandoff.Revoke;
        var tabs = catalog.TabsInSpace(owner, shown.SpaceId);
        if (tabs.Length == 0) return TabHandoff.Revoke;
        var next = tabs[Math.Min(slot.Value, tabs.Length - 1)];
        return new(new(owner.Id, next.Address), killPending || killAccepted ? HandoffFocus.FromSelection :
            paneFocused ? HandoffFocus.FromPane : HandoffFocus.None);
    }
}
