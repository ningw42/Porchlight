namespace Porchlight.Multiplexer;

public interface IMultiplexer : IAsyncDisposable
{
    MultiplexerSnapshot CurrentSnapshot { get; }

    // Invalidation only. May run synchronously or on a worker; pull the latest snapshot when ready.
    event Action? SnapshotChanged;
}
