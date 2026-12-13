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
    sealed class Placement(string? spaceId) { public readonly string? SpaceId = spaceId; }
    volatile Placement? latest;
    Placement shown;
    int? slot;
    bool killPending, killAccepted, streamExited, paneFocused, done;
    bool follow = true;
    bool Pending => killPending || killAccepted || streamExited || slot.HasValue;

    public SelectedTabExit(TerminalRef target, string? spaceId)
    {
        this.target = target;
        latest = shown = new(spaceId);
    }

    // Only the catalog writer publishes placement changes. A move and removal can arrive in one
    // frame, before the next UI repaint. Retain the last live placement through removal; even a
    // move away and back gets a fresh identity. All other state belongs to the window thread.
    internal void ObservePlacement(MachineDirectory catalog)
    {
        var owner = catalog.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
        if (owner == null) latest = null;
        else if (catalog.StartupSpace(owner, target.Address) is { } space && (latest is not { } last || last.SpaceId != space.Id))
            latest = new(space.Id);
    }

    public bool CreatingShell
    {
        get;
        set { field = value; if (value && Pending) follow = false; }
    }

    public void BeginKill()
    {
        killPending = true;
        if (CreatingShell) follow = false;
    }
    public void KillAccepted() => killAccepted = true;
    public void KillRefused()
    {
        killPending = false;
        if (!Pending) follow = true;
    }

    public void Cancel() => done = true;

    public void StreamEnded(EndKind kind, bool paneFocused)
    {
        if (CreatingShell) follow = false;
        streamExited = kind == EndKind.Exited;
        this.paneFocused = paneFocused;
        if (!streamExited && !killAccepted) done = true;
    }

    // Observe the outgoing strip before publishing the new one; subsequent refreshes have lost the slot.
    public TabHandoff? Reconcile(MachineDirectory catalog, IEnumerable<TerminalRef> outgoing)
    {
        if (done) return null;
        var placement = latest;
        var owner = catalog.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
        if (owner != null && catalog.StartupSpace(owner, target.Address) is { } liveSpace)
        {
            if (!Pending && placement != null && placement.SpaceId == liveSpace.Id) shown = placement;
            else if (shown.SpaceId != liveSpace.Id) follow = false;
            return null;
        }
        slot ??= outgoing.ToList().IndexOf(target);
        if (CreatingShell || owner == null || !ReferenceEquals(placement, shown)) follow = false;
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
