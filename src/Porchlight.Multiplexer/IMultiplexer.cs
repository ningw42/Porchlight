namespace Porchlight.Multiplexer;

public interface IMultiplexer : IAsyncDisposable
{
    MultiplexerSnapshot CurrentSnapshot { get; }

    // Invalidation only. May run synchronously or on a worker; pull the latest snapshot when ready.
    event Action? SnapshotChanged;

    // Never invokes output inline. Only invalid arguments throw; even immediate
    // runtime failures are reported through the handle's Ready and Completion.
    ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output);
}
