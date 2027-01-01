namespace Porchlight.Terminal.WinUI;

public sealed class TerminalHyperlinkRequestedEventArgs : EventArgs
{
    internal TerminalHyperlinkRequestedEventArgs(string uri) => Uri = uri;

    /// <summary>Untrusted OSC 8 target, not the label. The host must authorize it before launch.</summary>
    public string Uri { get; }
}
