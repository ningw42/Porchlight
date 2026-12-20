namespace Porchlight.Multiplexer;

public interface IMultiplexer : IAsyncDisposable
{
    MultiplexerSnapshot CurrentSnapshot { get; }

    // Seed at CurrentSnapshot and pull every subsequent revision in order.
    SnapshotCursor OpenCursor();

    // Invalidation only. May run synchronously or on a worker; pull the latest snapshot when ready.
    event Action? SnapshotChanged;

    // Only invalid IDs throw (synchronously). A source is a best-effort context hint.
    // Publish and signal placement before Created, and Ended before Disconnected on
    // connection loss. Disposal ends pending launches; callers cannot cancel them.
    Task<CreateResult> CreateSpaceAsync(MachineId machineId, TerminalSessionId? sourceSessionId = null);
    Task<CreateResult> CreateTabAsync(SpaceId spaceId, TerminalSessionId? sourceSessionId = null);

    // Gate on CanCloseTab. Only a default ID throws (synchronously). Confirm the
    // request without selecting, detaching or waiting for removal. On connection
    // loss or disposal publish and signal Ended before completing as Disconnected.
    Task<CloseResult> CloseTabAsync(TabId tabId);

    // Never invokes output inline. Only invalid arguments throw; even immediate
    // runtime failures are reported through the handle's Ready and Completion.
    ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output);
}
