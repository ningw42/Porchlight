namespace Porchlight.Terminal.WinUI;

internal readonly record struct PasteLifetime(long Generation, long Registration, ulong ResetEpoch);

public enum TerminalPasteTrigger { Keyboard, SecondaryClick }

/// <summary>Set Handled synchronously to claim the chord, then commit on the UI thread.</summary>
public sealed class TerminalPasteRequestedEventArgs : EventArgs
{
    private readonly WeakReference<SurfaceController> destination;
    private readonly PasteLifetime lifetime;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool consumed;

    internal TerminalPasteRequestedEventArgs(SurfaceController controller, PasteLifetime lifetime,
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
    public TerminalPasteResult TryPaste(string text)
    {
        SurfaceController.RequireUIThread(uiThread);
        ArgumentNullException.ThrowIfNull(text);
        if (consumed || !Handled) return TerminalPasteResult.Ineligible;
        consumed = true;
        return destination.TryGetTarget(out var controller)
            ? controller.TryPaste(text, lifetime) : TerminalPasteResult.Ineligible;
    }
}
