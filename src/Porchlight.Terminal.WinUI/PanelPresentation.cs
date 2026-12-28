using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed class PanelPresentation(SwapChainPanel panel) : IPresentation
{
    public IDisposable RequestFrame(Action render) => new FrameRequest(render);
    public IPresentationLease Open() => new PanelLease(panel.As<ISwapChainPanelNative>());

    private sealed class FrameRequest : IDisposable
    {
        private Action? callback;

        internal FrameRequest(Action render)
        {
            callback = render;
            CompositionTarget.Rendering += Render;
        }

        private void Render(object? sender, object args)
        {
            var render = callback;
            Dispose();
            render?.Invoke();
        }

        public void Dispose()
        {
            if (callback is null) return;
            callback = null;
            CompositionTarget.Rendering -= Render;
        }
    }

    [ComImport, Guid("63aad0b8-7c24-40ff-85a8-640d944cc325"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISwapChainPanelNative
    {
        [PreserveSig] int SetSwapChain(nint swapChain);
    }

    private sealed class PanelLease(ISwapChainPanelNative panel) : IPresentationLease
    {
        private const uint DxgiErrorDeviceRemoved = 0x887A0005;
        private const uint DxgiErrorDeviceReset = 0x887A0007;
        private const uint DxgiErrorDriverInternalError = 0x887A0020;
        private readonly TargetHandle target = new(TargetKind.Composition, Driver.Auto);

        public PresentationResult Present(SurfaceHandle surface, bool force)
        {
            var result = target.Draw(surface, force, out var chain);
            if (chain == 0) return result;
            int hr = panel.SetSwapChain(chain);
            if (hr >= 0) return result;
            var status = (uint)hr is DxgiErrorDeviceRemoved or DxgiErrorDeviceReset or DxgiErrorDriverInternalError
                ? Status.DeviceLost : Status.RenderFailed;
            return result with { Status = status, HResult = hr };
        }

        public void Dispose()
        {
            try
            {
                int hr = panel.SetSwapChain(0);
                if (hr < 0) System.Diagnostics.Trace.TraceError($"Failed to detach terminal swap chain: 0x{hr:X8}");
            }
            finally { target.Dispose(); }
        }
    }
}
