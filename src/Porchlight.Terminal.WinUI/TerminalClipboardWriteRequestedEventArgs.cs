namespace Porchlight.Terminal.WinUI;

public enum TerminalClipboardWriteOrigin { User, Program }

/// <summary>Apply the requested write synchronously. A null value denotes a program clear.</summary>
public sealed class TerminalClipboardWriteRequestedEventArgs : EventArgs
{
    internal TerminalClipboardWriteRequestedEventArgs(TerminalClipboardWriteOrigin origin, string? text)
        => (Origin, Text) = (origin, text);

    public TerminalClipboardWriteOrigin Origin { get; }
    public string? Text { get; }
}
