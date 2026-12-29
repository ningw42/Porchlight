namespace Porchlight.Terminal.WinUI;

/// <summary>Host-owned transport. Spans are borrowed only for the duration of the call.</summary>
public interface ITerminalByteSink
{
    /// <summary>UI thread only.</summary>
    void SendUserInput(ReadOnlySpan<byte> bytes);

    /// <summary>
    /// Synchronous on the Write caller. Copy before returning; never wait on
    /// the UI thread or re-enter the binding. Throw to retire the stream.
    /// </summary>
    void SendProtocolReply(ReadOnlySpan<byte> bytes);
    void OnGridResized(TerminalGridSize size) { }
    void OnFocusChanged(bool focused) { }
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
