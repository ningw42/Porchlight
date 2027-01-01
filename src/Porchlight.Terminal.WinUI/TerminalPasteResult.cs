namespace Porchlight.Terminal.WinUI;

public enum TerminalPasteStatus { Ineligible, Empty, Sent, Unsafe }

/// <summary>Sent means submitted to the input sink. Only Unsafe offers confirmation.</summary>
public readonly struct TerminalPasteResult
{
    public TerminalPasteStatus Status { get; }
    public TerminalPasteConfirmation? Confirmation { get; }

    internal static TerminalPasteResult Ineligible => default;
    internal static TerminalPasteResult Empty => new(TerminalPasteStatus.Empty);
    internal static TerminalPasteResult Sent => new(TerminalPasteStatus.Sent);
    internal static TerminalPasteResult Unsafe(TerminalPasteConfirmation confirmation) => new(TerminalPasteStatus.Unsafe, confirmation);

    private TerminalPasteResult(TerminalPasteStatus status, TerminalPasteConfirmation? confirmation = null)
        => (Status, Confirmation) = (status, confirmation);
}

/// <summary>One UI-thread decision about a rejected paste. Does not keep the destination alive.</summary>
public sealed class TerminalPasteConfirmation
{
    private readonly WeakReference<SurfaceController> destination;
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    internal TerminalPasteConfirmation(SurfaceController controller) => destination = new(controller);

    /// <summary>Whether the host should still offer this decision. Approval rechecks eligibility.</summary>
    public bool IsPending
    {
        get
        {
            SurfaceController.RequireUIThread(uiThread);
            return destination.TryGetTarget(out var controller) && controller.IsPastePending(this);
        }
    }

    public TerminalPasteResult TryConfirm()
    {
        SurfaceController.RequireUIThread(uiThread);
        return destination.TryGetTarget(out var controller)
            ? controller.ConfirmPaste(this) : TerminalPasteResult.Ineligible;
    }

    public void Dismiss()
    {
        SurfaceController.RequireUIThread(uiThread);
        if (destination.TryGetTarget(out var controller)) controller.DismissPaste(this);
    }
}
