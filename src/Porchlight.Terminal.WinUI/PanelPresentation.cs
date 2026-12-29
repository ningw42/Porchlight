using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WinRT;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed class PanelPresentation(SwapChainPanel panel, ScrollBar scrollbar) : IPresentation
{
    public event Action<ulong>? ScrollRequested;
    public IDisposable RequestFrame(Action render) => new FrameRequest(render);
    public IPresentationLease Open() => new PanelLease(panel.As<ISwapChainPanelNative>(), scrollbar, row => ScrollRequested?.Invoke(row));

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

    private sealed class PanelLease : IPresentationLease
    {
        private const uint DxgiErrorDeviceRemoved = 0x887A0005;
        private const uint DxgiErrorDeviceReset = 0x887A0007;
        private const uint DxgiErrorDriverInternalError = 0x887A0020;
        // Present on a bound chain can reach DWM one frame before the XAML thumb.
        // Draw off-panel, then commit both the binding and scrollbar in the same XAML pass.
        // Each chain pointer is borrowed for the lifetime of its owning target.
        private (TargetHandle Target, nint Chain) front = (new(TargetKind.Composition, Driver.Auto), 0);
        private (TargetHandle Target, nint Chain) back = (new(TargetKind.Composition, Driver.Auto), 0);

        private readonly ISwapChainPanelNative panel;
        private readonly ScrollBar bar;
        private readonly Action<ulong> scroll;
        private bool updating;
        private ulong committedOffset;

        internal PanelLease(ISwapChainPanelNative panel, ScrollBar bar, Action<ulong> scroll)
        {
            this.panel = panel;
            this.bar = bar;
            this.scroll = scroll;
            bar.Scroll += OnScroll;
        }

        private void OnScroll(object sender, ScrollEventArgs args)
        {
            if (updating) return;
            // ScrollBar applies a gesture before raising Scroll. Do not let a
            // held or no-op request move the thumb ahead of the committed pixels.
            var requested = args.NewValue;
            updating = true;
            try { bar.Value = committedOffset; }
            finally { updating = false; }
            if (args.ScrollEventType != ScrollEventType.EndScroll)
                scroll(requested >= bar.Maximum ? ulong.MaxValue : (ulong)Math.Round(requested));
        }

        public PresentationResult Present(SurfaceHandle surface, bool force)
        {
            var result = back.Target.Draw(surface, force, out var chain);
            if (result.Status != Status.Ok || result.Outcome != FrameOutcome.Drawn) return result;
            if (chain != 0) back.Chain = chain;
            int hr = panel.SetSwapChain(back.Chain);
            if (hr < 0)
            {
                var status = (uint)hr is DxgiErrorDeviceRemoved or DxgiErrorDeviceReset or DxgiErrorDriverInternalError
                    ? Status.DeviceLost : Status.RenderFailed;
                return result with { Status = status, HResult = hr };
            }
            (front, back) = (back, front);
            var state = result.State.Scrollbar;
            updating = true;
            try
            {
                bar.IsEnabled = state.Maximum > 0;
                bar.Maximum = state.Maximum;
                bar.ViewportSize = bar.LargeChange = state.VisibleRows;
                bar.Value = committedOffset = state.Offset;
                bar.Opacity = 1;
                bar.IsHitTestVisible = true;
            }
            finally { updating = false; }
            return result;
        }

        public void Dispose()
        {
            try
            {
                bar.Scroll -= OnScroll;
                bar.IsHitTestVisible = false;
                bar.Opacity = 0;
                int hr = panel.SetSwapChain(0);
                if (hr < 0) System.Diagnostics.Trace.TraceError($"Failed to detach terminal swap chain: 0x{hr:X8}");
            }
            finally
            {
                front.Target.Dispose();
                back.Target.Dispose();
            }
        }
    }
}
