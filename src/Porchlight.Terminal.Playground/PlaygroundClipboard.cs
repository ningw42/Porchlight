using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal sealed class PlaygroundClipboard(Func<object?> currentView, Action<string> write, Action<string> report)
{
    internal void WriteRequested(object? sender, TerminalClipboardWriteRequestedEventArgs args)
    {
        if (sender is null || !ReferenceEquals(sender, currentView()) ||
            args is not { Origin: TerminalClipboardWriteOrigin.User, Text: { Length: > 0 } text }) return;
        try { write(text); }
        catch (Exception)
        {
            // Neither the contents nor the Windows exception belong in diagnostics.
            report("Copy failed");
            return;
        }
        report("Copied");
    }
}
