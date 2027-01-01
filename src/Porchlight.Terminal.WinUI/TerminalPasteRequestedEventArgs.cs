namespace Porchlight.Terminal.WinUI;

internal readonly record struct RequestLifetime(long Generation, long Registration);

public enum TerminalPasteTrigger { Keyboard, SecondaryClick }

/// <summary>Set Handled synchronously to claim the chord, then commit on the UI thread.</summary>
public sealed class TerminalPasteRequestedEventArgs : EventArgs
{
    private readonly WeakReference<SurfaceController> destination;
    private readonly RequestLifetime lifetime;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool consumed;

    internal TerminalPasteRequestedEventArgs(SurfaceController controller, RequestLifetime lifetime,
        TerminalPasteTrigger trigger, bool shift)
    {
        destination = new(controller);
        this.lifetime = lifetime;
        Trigger = trigger;
        IsShiftPressed = shift;
    }

    public TerminalPasteTrigger Trigger { get; }
    public bool IsShiftPressed { get; }
    public bool Handled { get; set; }

    internal void EndDispatch() => consumed |= !Handled;

    /// <summary>Commit once, only while the original input destination remains active.</summary>
    public bool TryPaste(string text)
    {
        SurfaceController.RequireUIThread(uiThread);
        ArgumentNullException.ThrowIfNull(text);
        if (consumed || !Handled) return false;
        consumed = true;
        return text.Length != 0 && destination.TryGetTarget(out var controller)
            && controller.CommitPaste(text, lifetime);
    }
}
