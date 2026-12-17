namespace Porchlight.Core;

public sealed class CatalogRefreshQueue
{
    readonly Lock gate = new();
    readonly Func<Action, bool> tryEnqueue;
    readonly Action drain;
    bool queued;

    public CatalogRefreshQueue(Func<Action, bool> tryEnqueue, Action refresh)
    {
        this.tryEnqueue = tryEnqueue;
        drain = () =>
        {
            // Re-arm before the snapshot so a change that overtakes it schedules another refresh.
            lock (gate) queued = false;
            refresh();
        };
    }

    public void Post()
    {
        lock (gate)
        {
            if (queued) return;
            queued = true; // An inline dispatcher can drain before tryEnqueue returns.
            if (!tryEnqueue(drain)) queued = false;
        }
    }
}
