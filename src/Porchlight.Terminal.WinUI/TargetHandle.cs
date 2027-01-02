using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed class TargetHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal TargetHandle(TargetKind kind, Driver driver) : base(true)
    {
        var status = CreateTarget(kind, driver, out var value);
        if (status != Status.Ok) throw new InvalidOperationException(Marshal.PtrToStringUTF8(ResultString(status)));
        SetHandle(value);
    }

    internal PresentationResult Draw(SurfaceHandle surface, bool force, out nint bindSwapChain)
    {
        var status = NativeMethods.Draw(this, surface, force ? DrawForce : 0, out var frame);
        bindSwapChain = frame.BindSwapChain;
        return new(status, frame.Outcome, frame.State.Columns == 0 ? default : frame.State.ToState(), frame.GraphicsHR, frame.Text);
    }

    protected override bool ReleaseHandle()
    {
        DestroyTarget(ref handle);
        return true;
    }
}
