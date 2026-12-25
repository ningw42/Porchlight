using System.Collections.Immutable;

namespace Porchlight.Multiplexer;

public interface IMultiplexer : IAsyncDisposable
{
    MultiplexerSnapshot CurrentSnapshot { get; }

    // Seed at CurrentSnapshot and pull every subsequent revision in order.
    SnapshotCursor OpenCursor();

    // Invalidation only. May run synchronously or on a worker; pull the latest snapshot when ready.
    event Action? SnapshotChanged;

    // Watch one ready, uncovered pane independently of terminal focus. Null or an
    // ineligible session clears the watch; a default ID always throws synchronously.
    // Cancel pending raises or retract delivered attention before returning, even
    // if the roster update is published later. Repeating the same watch is inert.
    void Watch(TerminalSessionId? sessionId);

    // SnapshotChanged also invalidates this outbox. Consume each session's latest
    // edge once, oldest first. Baselines never raise; final retractions survive Ended.
    ImmutableArray<AttentionChange> DrainAttention();

    // Client-local colors for future launches, independent of connection state.
    // No I/O or catalog change. Cell measurements belong to individual views.
    void SetLaunchDisplay(TerminalDisplay display);

    // Only invalid IDs throw (synchronously). A source is a best-effort context hint.
    // Publish and signal placement before Created, and Ended before Disconnected on
    // connection loss. Disposal ends pending launches; callers cannot cancel them.
    Task<CreateResult> CreateSpaceAsync(MachineId machineId, TerminalSessionId? sourceSessionId = null);
    Task<CreateResult> CreateTabAsync(SpaceId spaceId, TerminalSessionId? sourceSessionId = null);

    // Retry this configured machine without selecting it or creating a session.
    // Independent across machines. Only a default ID throws (synchronously).
    // On loss or disposal publish and signal Ended before returning Disconnected.
    Task<ReconnectResult> ReconnectMachineAsync(MachineId machineId);

    // Gate on CanCloseTab. Only a default ID throws (synchronously). Confirm the
    // request without selecting, detaching or waiting for removal. On connection
    // loss or disposal publish and signal Ended before completing as Disconnected.
    Task<CloseResult> CloseTabAsync(TabId tabId);

    // Never invokes output inline. Only invalid arguments throw; even immediate
    // runtime failures are reported through the handle's Ready and Completion.
    ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output, TerminalDisplay? display = null);
}
