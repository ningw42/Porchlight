namespace Porchlight.Multiplexer;

public readonly record struct TerminalSize
{
    public int Rows { get; }
    public int Columns { get; }

    public TerminalSize(int rows, int columns)
    {
        if (rows is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(rows));
        if (columns is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(columns));
        Rows = rows;
        Columns = columns;
    }
}

public enum AttachmentEndKind { Detached, Unavailable, Exited, Disconnected }

public sealed record AttachmentEnd
{
    public AttachmentEndKind Kind { get; }
    public string? Message { get; }

    public AttachmentEnd(AttachmentEndKind kind, string? message)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (kind == AttachmentEndKind.Detached)
        {
            if (message != null) throw new ArgumentException("Detach must be silent.", nameof(message));
        }
        else ArgumentException.ThrowIfNullOrWhiteSpace(message);
        Kind = kind;
        Message = message;
    }
}

// Serial callbacks on an adapter worker, never on the transport reader. Throwing
// from either callback disconnects this attachment, not the multiplexer.
public interface ITerminalOutput
{
    // Nonempty, ordered VT bytes. Returning credits the original bytes.
    void Write(ReadOnlySpan<byte> bytes);

    // Flush only after the last bytes of an uninterrupted, confirmed program exit.
    void EndOfStream() { }
}

// Disposal ends only this attachment. It is idempotent and joins Completion.
public interface ITerminalAttachment : IAsyncDisposable
{
    // Monotonic; true as soon as detach, retirement or the exit drain begins.
    bool IsEnding { get; }

    // Neither task faults or cancels. Ready is true only for a grant before ending.
    Task<bool> Ready { get; }
    // Resolves after Ready and the last in-flight output callback.
    Task<AttachmentEnd> Completion { get; }

    // FIFO even before grant. Copy spans on return; ignore empty spans and late
    // calls. A sink can send an automatic reply from inside Write.
    void SendInput(ReadOnlySpan<byte> bytes);
    void SendAutomaticReply(ReadOnlySpan<byte> bytes);
    void Resize(TerminalSize size);
    void Focus(bool focused);

    // Same FIFO. Omitted cells retain the last measurement. Never resizes or
    // claims size leadership. Null is invalid even on an ended attachment.
    void UpdateDisplay(TerminalDisplay display);
}
