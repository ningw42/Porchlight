using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal sealed class PlaygroundClipboard(Func<object?> currentView, Func<bool> programWritesAllowed,
    Action<string> write, Action clear, Action<string> report)
{
    internal void WriteRequested(object? sender, TerminalClipboardWriteRequestedEventArgs args)
    {
        if (sender is null || !ReferenceEquals(sender, currentView())) return;
        if (args.Origin == TerminalClipboardWriteOrigin.Program)
        {
            if (!programWritesAllowed()) return;
        }
        else if (args.Origin != TerminalClipboardWriteOrigin.User || string.IsNullOrEmpty(args.Text)) return;
        try
        {
            if (args.Text is null) clear();
            else write(args.Text);
        }
        catch (Exception)
        {
            // Neither the contents nor the Windows exception belong in diagnostics.
            report("Copy failed");
            return;
        }
        report(args.Text is null ? "Cleared" : "Copied");
    }
}
