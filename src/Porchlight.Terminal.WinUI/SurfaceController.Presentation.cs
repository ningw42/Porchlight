using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController
{
    // UI-thread state. Worker writes only enqueue changes; they never touch a panel or a tick.
    private readonly IPresentation? presentation;
    private IPresentationLease? lease;
    private IDisposable? tick;
    private bool forceRedraw;
    private bool recovering;
    private int presentationEpoch;

    private void UpdatePresentation()
    {
        if (disposed || faulted || IsHidden || viewport is null)
        {
            recovering = false;
            ReleasePresentation();
        }
        else if (lease is null && !recovering && presentation is not null && OpenLease())
        {
            RequestFrame();
        }
    }

    private bool OpenLease()
    {
        try
        {
            lease = presentation!.Open();
            forceRedraw = true;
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
        previous?.Dispose();
    }

    private void RequestFrame()
    {
        if ((lease is null && !recovering) || faulted) return;
        if (State.RenderHold)
        {
            CancelFrame();
            return;
        }
        if (tick is not null) return;
        var epoch = presentationEpoch;
        tick = presentation!.RequestFrame(() =>
        {
            if (epoch != presentationEpoch) return;
            tick = null;
            lock (gate)
            {
                if (disposed || faulted || surface.State.RenderHold) return;
                // A write queued before this tick is included in the coming snapshot.
                pending &= ~ChangedFlags.Frame;
            }
            if (lease is null && !OpenLease()) return;
            var result = lease!.Present(surface, forceRedraw);
            if (epoch != presentationEpoch) return;
            if (result.Status == Status.Faulted)
            {
                // A worker can retire the stream between the precheck and native snapshot.
                lock (gate) Fault();
            }
            else if (result.Status != Status.Ok)
            {
                FailPresentation(result.Status, result.HResult);
            }
            else if (result.Outcome == FrameOutcome.Drawn)
            {
                forceRedraw = recovering = false;
            }
        });
    }

    private void FailPresentation(Status status, int hresult)
    {
        ReleasePresentation();
        if (status == Status.DeviceLost && !recovering)
        {
            recovering = true;
            RequestFrame();
            return;
        }
        var lost = recovering || status == Status.DeviceLost;
        recovering = false;
        PresentationFailed?.Invoke(this, new(lost, hresult));
    }
}
