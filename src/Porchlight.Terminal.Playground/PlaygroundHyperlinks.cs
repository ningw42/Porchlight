using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal sealed class PlaygroundHyperlinks(Func<object?> currentView, Func<Uri, Task<bool>> launch, Action<string> report)
{
    internal async void HyperlinkRequested(object? sender, TerminalHyperlinkRequestedEventArgs args)
    {
        if (sender is null || !ReferenceEquals(sender, currentView())) return;
        // System.Uri accepts and trims some leading/trailing whitespace.
        if (args.Uri.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            !Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
        {
            report("Link blocked");
            return;
        }

        bool opened;
        try { opened = await launch(uri); }
        catch (Exception) { opened = false; } // A launcher error may contain the target.
        if (ReferenceEquals(sender, currentView())) report(opened ? "Link opened" : "Link failed");
    }
}
