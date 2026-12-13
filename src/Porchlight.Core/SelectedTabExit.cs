namespace Porchlight.Core;

public enum HandoffFocus { None, FromPane, FromSelection }
public sealed record TabHandoff(TerminalRef? Neighbor, HandoffFocus Focus = HandoffFocus.None);

// One selection's lifetime, including the interval after its stream ends but before its tab disappears.
public sealed class SelectedTabExit(TerminalRef target, string? spaceId)
{
    int? slot;
    bool killPending, killAccepted, streamExited, paneFocused, done;

    bool follow = true;
    bool Pending => killPending || killAccepted || streamExited || slot.HasValue;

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
        var owner = catalog.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
        if (owner == null) { done = true; return killAccepted || streamExited ? new(null) : null; }
        if (catalog.StartupSpace(owner, target.Address) is { } liveSpace)
        {
            if (!Pending) spaceId = liveSpace.Id;
            else if (spaceId != liveSpace.Id) follow = false;
            return null;
        }
        slot ??= outgoing.ToList().IndexOf(target);
        if (CreatingShell) follow = false;
        if (!streamExited && !killAccepted) return null;
        done = true;
        if (!follow) return new(null);
        var next = catalog.On(owner).Where(t => t.Space.Id == spaceId).Take(slot.Value + 1).LastOrDefault();
        return next == null ? new(null) : new(new(owner.Id, next.Address),
            killPending || killAccepted ? HandoffFocus.FromSelection : paneFocused ? HandoffFocus.FromPane : HandoffFocus.None);
    }
}
