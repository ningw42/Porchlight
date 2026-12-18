using System.Collections.Concurrent;
using Porchlight.Core;

namespace Porchlight.Multiplexer.HerdrCore;

public sealed partial class HerdrCoreMultiplexer : IMultiplexer
{
    sealed record Publication(MultiplexerSnapshot Snapshot, MachineDirectory Directory);
    readonly CoreSession session;
    readonly ConcurrentQueue<CoreSession.CatalogState> pending = new();
    readonly object gate = new();
    volatile Publication published = new(MultiplexerSnapshot.Empty, new([], []));
    long revision;
    bool failed;

    public MultiplexerSnapshot CurrentSnapshot => published.Snapshot;
    public event Action? SnapshotChanged;

    public HerdrCoreMultiplexer(CoreSession session)
    {
        this.session = session;
        session.SubscribeCatalog(pending.Enqueue, Publish);
        Publish();
    }

    void Publish()
    {
        // Capture order is Core gate order. Any worker can drain, but a slower projection
        // must never replace a newer one. Observers can re-enter without holding either gate.
        while (true)
        {
            lock (gate)
            {
                if (!pending.TryDequeue(out var state)) return;
                bool disconnected = state.Directory.Machines.Count == 0;
                if (failed && !disconnected) continue;
                try
                {
                    var snapshot = disconnected ? MultiplexerSnapshot.Empty : SnapshotProjection.Project(++revision, state);
                    published = new(snapshot, state.Directory);
                }
                catch (Exception)
                {
                    failed = true;
                    session.FailCatalog("Invalid herdr-core catalog. Reconnect to refresh the terminal list.");
                    continue; // Teardown still publishes the empty directory.
                }
            }
            SnapshotChanged?.Invoke();
        }
    }
}
