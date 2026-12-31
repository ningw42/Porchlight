namespace Porchlight.Terminal.WinUI;

public enum TerminalUserInputKind : byte { Keyboard = 0, Paste = 1, Pointer = 2 }

/// <summary>Host-owned transport. Spans are borrowed only for the duration of the call.</summary>
public interface ITerminalByteSink
{
    /// <summary>Transport input capability, read once on Connect and immutable for the connection.</summary>
    TerminalInputMode InputMode => TerminalInputMode.Vt;

    /// <summary>UI thread only. Copy before returning; never block on transport I/O.</summary>
    void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind);

    /// <summary>
    /// Synchronous on the Write caller. Copy before returning; never wait on
    /// the UI thread or re-enter the binding. Throw to retire the stream.
    /// </summary>
    void SendProtocolReply(ReadOnlySpan<byte> bytes);
    /// <summary>
    /// UI thread only. The effective-focus edge and optional DECSET 1004 report
    /// travel together. Copy the report before returning; never block on I/O.
    /// </summary>
    void OnFocusChanged(bool focused, ReadOnlySpan<byte> report);

    void OnGridResized(TerminalGridSize size) { }
    void OnCellMeasured(TerminalCellSize size) { }
}

/// <summary>Worker-safe inbound stream. Dispose detaches it, not the terminal session.</summary>
public interface ITerminalViewBinding : IDisposable
{
    void Write(ReadOnlySpan<byte> bytes);
    void CommitInitialVt();
    void Complete();
    void Reset();
}
