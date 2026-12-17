namespace Porchlight.Core;

// The reader collects hints while consuming a frame. Only after crediting that frame
// does it commit the sequence and compete with the timer for the request slot under gate.
internal sealed class MachineWatch(TimeProvider time, object gate, IReadOnlyList<Machine> initial, Action request)
{
    IReadOnlyList<Machine> machines = initial;
    readonly HashSet<string> hinted = [], pending = [];
    bool missed, removed, polling;
    ITimer? timer;
    ulong consumed;
    public ulong? RequestedAt { get; private set; }

    public void ObserveAlias(string alias)
    {
        if (!machines.Any(m => m.RouteAlias == alias && m.Available) && hinted.Add(alias)) pending.Add(alias);
    }

    public bool Bound(string address) => LiveTerminal.AliasOf(address) is { } alias && machines.Any(m => m.RouteAlias == alias);
    public void Removed() => removed = true;
    public void Missed() => missed = true;

    public void Start(ulong sequence)
    {
        Consumed(sequence);
        if (RequestedAt == null) Schedule();
    }

    public void Consumed(ulong sequence)
    {
        consumed = sequence;
        if (RequestedAt == null && (missed || removed || pending.Count != 0)) Request();
        else if (RequestedAt == consumed) ClearHints();
    }

    public void Confirmed(IReadOnlyList<Machine> current, bool hasHolds)
    {
        machines = current;
        RequestedAt = null;
        // Don't let an unknown alias re-trigger its own check. Re-arm it on a passive
        // listing, except when the edge itself arrived during that poll.
        if (polling) hinted.IntersectWith(pending);
        polling = false;
        hinted.RemoveWhere(alias => current.Any(m => m.RouteAlias == alias && m.Available));
        if (missed || hasHolds || pending.Any(alias => !current.Any(m => m.RouteAlias == alias))) Request();
        else
        {
            ClearHints();
            Schedule();
        }
    }

    void Schedule()
    {
        int seconds = machines.Any(m => m.State == "connecting") ? 1 : 10;
        ITimer? scheduled = null;
        timer = scheduled = time.CreateTimer(_ => {
            // A disposed callback may already be waiting for gate.
            lock (gate)
            {
                if (timer != scheduled) return;
                Request(passive: true);
            }
        }, null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
    }

    void ClearHints() { missed = removed = false; pending.Clear(); }

    void Request(bool passive = false)
    {
        Stop();
        polling = passive;
        if (!passive) ClearHints();
        RequestedAt = consumed;
        request();
    }

    public void Stop() { timer?.Dispose(); timer = null; }
}
