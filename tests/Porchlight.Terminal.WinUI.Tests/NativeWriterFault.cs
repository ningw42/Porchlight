using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Terminal.WinUI.Tests;

internal sealed class NativeWriterFault
{
    private SurfaceHandle? surface;

    internal NativeMethods.Status Measure(SurfaceHandle handle, in Viewport viewport, out NativeMethods.LayoutResult result)
    {
        surface = handle;
        return NativeMethods.SetViewport(handle, in viewport, out result);
    }

    // Stop at the native/managed handoff, before the binding observes InputReset.
    internal void SplitReset()
    {
        Assert.IsNotNull(surface);
        surface.Write("\x1b"u8, [], out _);
        surface.Write("c"u8, [], out var changed);
        Assert.IsTrue(changed.HasFlag(ChangedFlags.InputReset));
    }

    // Overflow the native reply queue without publishing the managed writer fault.
    internal unsafe void OverflowReplies()
    {
        Assert.IsNotNull(surface);
        var flood = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
        SurfaceHandle.WriteResult result;
        fixed (byte* data = flood)
            Assert.AreEqual(NativeMethods.Status.Faulted,
                NativeMethods.Write(surface, data, (nuint)flood.Length, null, 0, &result, out _));
    }
}
