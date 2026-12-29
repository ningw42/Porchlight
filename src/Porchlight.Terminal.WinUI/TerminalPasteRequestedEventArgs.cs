namespace Porchlight.Terminal.WinUI;

/// <summary>Set Handled synchronously to claim the chord, then commit on the UI thread.</summary>
public sealed class TerminalPasteRequestedEventArgs : EventArgs
{
    private readonly WeakReference<SurfaceController> destination;
    private readonly long generation;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool consumed;

    internal TerminalPasteRequestedEventArgs(SurfaceController controller, long generation, bool shift)
    {
        destination = new(controller);
        this.generation = generation;
        IsShiftPressed = shift;
    }

    public bool IsShiftPressed { get; }
    public bool Handled { get; set; }

    /// <summary>Commit once, only while the original input destination remains active.</summary>
    public bool TryPaste(string text)
    {
        SurfaceController.RequireUIThread(uiThread);
        ArgumentNullException.ThrowIfNull(text);
        if (consumed || text.Length == 0 || !destination.TryGetTarget(out var controller)) return false;
        consumed = true;
        return controller.CommitPaste(text, generation);
    }
}
