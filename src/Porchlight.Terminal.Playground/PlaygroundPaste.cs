using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal delegate Task<string> ClipboardTextReader();

internal sealed class PlaygroundPaste(Func<object?> currentView, Func<ClipboardTextReader?> openText, Action<bool> showWarning)
{
    private (WeakReference<object> View, TerminalPasteConfirmation Decision)? pending;
    private long generation;

    internal void PasteRequested(object? sender, TerminalPasteRequestedEventArgs args)
    {
        if (sender is null || !ReferenceEquals(sender, currentView())) return;
        ReadClipboard(new(sender), args);
    }

    private bool IsCurrent(WeakReference<object> source) =>
        source.TryGetTarget(out var view) && ReferenceEquals(view, currentView());

    private async void ReadClipboard(WeakReference<object> source, TerminalPasteRequestedEventArgs args)
    {
        ClipboardTextReader? read;
        try { read = openText(); }
        catch (Exception) { return; }
        if (read is null) return;
        args.Handled = true;
        var request = BeginPaste();
        string text;
        try { text = await read(); }
        catch (Exception) { return; } // Losing the clipboard owner cannot unclaim the press.
        if (request == generation && IsCurrent(source)) Offer(source, args.TryPaste(text));
    }

    internal void PasteSample(object view, Func<string, TerminalPasteResult> paste, string sample)
    {
        var request = BeginPaste();
        if (request == generation && ReferenceEquals(view, currentView())) Offer(new(view), paste(sample));
    }

    // A slow, older read must not replace the text behind a newer warning.
    private long BeginPaste()
    {
        var request = ++generation;
        Resolve(confirm: false);
        return request;
    }

    private void Offer(WeakReference<object> source, TerminalPasteResult result)
    {
        if (result.Confirmation is not { } decision) return;
        pending = (source, decision);
        showWarning(true);
    }

    internal void Confirm() => Resolve(confirm: true);
    internal void Dismiss() => BeginPaste();

    private void Resolve(bool confirm)
    {
        if (pending is not { } request) return;
        pending = null;
        showWarning(false);
        if (confirm && IsCurrent(request.View)) request.Decision.TryConfirm();
        else request.Decision.Dismiss();
    }
}
