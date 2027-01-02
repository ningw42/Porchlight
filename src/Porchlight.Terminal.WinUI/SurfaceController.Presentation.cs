using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController
{
    // UI-thread state. Worker writes only enqueue changes; they never touch a panel or a tick.
    private readonly IPresentation? presentation;
    private IPresentationLease? lease;
    private IDisposable? tick;
    private bool recovering;
    private bool presentationFailed;
    private int presentationEpoch;

    internal event EventHandler? FrameCommitted;
    private PresentationResult? presented;
    internal TerminalState? PresentedState => presented?.State;
    internal TextBasis? PresentedTextBasis => presented?.Text;

    private bool Eligible => !disposed && !faulted && !IsHidden && viewport is not null && !priming
        && State is { IsMeasured: true, Phase: TerminalPhase.Live or TerminalPhase.Ended, RenderHold: false } state
        && state.Revision != PresentedState?.Revision;

    private void UpdatePresentation(bool layoutChanged = false)
    {
        if (presentation is null) return;
        if (layoutChanged) presentationFailed = false;
        if (disposed || faulted || IsHidden || viewport is null)
        {
            recovering = presentationFailed = false;
            ReleasePresentation();
        }
        else if (!Eligible)
        {
            if (tick is not null) CancelFrame();
        }
        else if (tick is null && !presentationFailed && (lease is not null || recovering || OpenLease()))
        {
            RequestFrame();
        }
    }

    private bool OpenLease()
    {
        try
        {
            lease = presentation!.Open();
            return true;
        }
        catch (Exception error)
        {
            FailPresentation(Status.RenderFailed, error.HResult);
            return false;
        }
    }

    private void CancelFrame()
    {
        presentationEpoch++;
        tick?.Dispose();
        tick = null;
    }

    private void ReleasePresentation()
    {
        CancelFrame();
        var previous = lease;
        lease = null;
        presented = null;
        if (previous is not null) ProcessPointer(new() { Action = PointerAction.DiscardFrame });
        // Losing the target can invalidate an otherwise interactive view.
        // Revoke capture before detaching the panel can reenter the controller.
        if (CanReceiveInput) CancelScreenInteraction();
        previous?.Dispose();
        if (previous is not null) NotifyCompositionLayout();
    }

    private void RequestFrame()
    {
        var epoch = presentationEpoch;
        tick = presentation!.RequestFrame(() =>
        {
            if (epoch != presentationEpoch) return;
            tick = null;
            lock (gate)
            {
                if (!Eligible) return;
                // A write queued before this tick is included in the coming snapshot.
                pending &= ~ChangedFlags.Frame;
            }
            if (lease is null && !OpenLease()) return;
            var result = lease!.Present(surface, PresentedState is null);
            if (epoch != presentationEpoch) return;
            if (result.Status == Status.Faulted)
            {
                // A worker can retire the stream between the precheck and native snapshot.
                Fault();
            }
            else if (result.Status != Status.Ok)
            {
                FailPresentation(result.Status, result.HResult);
            }
            else if (result.Outcome == FrameOutcome.Drawn)
            {
                recovering = false;
                presented = result;
                RefreshLink();
                if (epoch == presentationEpoch) NotifyCompositionLayout();
                if (epoch == presentationEpoch) FrameCommitted?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    private void FailPresentation(Status status, int hresult)
    {
        ReleasePresentation();
        if (status == Status.DeviceLost && !recovering)
        {
            recovering = true;
            UpdatePresentation();
            return;
        }
        presentationFailed = true;
        var lost = recovering;
        recovering = false;
        PresentationFailed?.Invoke(this, new(lost, hresult));
    }
}
