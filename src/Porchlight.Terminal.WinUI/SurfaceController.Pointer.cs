using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController
{
    private readonly IPointerPlatform pointerPlatform;

    private uint? activePointer;
    private IDisposable? capture;
    private long pointerGeneration;
    private PointerPosition dragPoint;
    private IDisposable? autoscroll;
    private uint autoscrollIntervalMs;

    internal string ReadSelectedText()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ThrowIfFaulted();
        return surface.ReadSelectedText();
    }

    internal void ClearSelection()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ThrowIfFaulted();
        Changed(surface.ClearSelection());
    }

    internal bool CanHandlePointer => CanReceiveInput && !priming && (presentation is null
        ? State.Phase is TerminalPhase.Live or TerminalPhase.Ended
        : PresentedState is not null);

    internal bool PointerPressed(uint id, PointerPosition point, bool alt, Action focus, Func<IDisposable?> tryCapture)
    {
        RequireUIThread(uiThread);
        if (activePointer is not null || !CanHandlePointer) return false;
        var generation = pointerGeneration;
        focus();
        if (generation != pointerGeneration || !CanHandlePointer) return false;

        var click = pointerPlatform.GetClickMetrics(viewport?.ScaleX ?? 1, viewport?.ScaleY ?? 1);
        var result = SendPointer(new()
        {
            Action = PointerAction.Begin, Buttons = PointerButtons.Left, XPx = point.XPx, YPx = point.YPx,
            TimeNs = click.TimeNs, RepeatIntervalNs = click.IntervalNs,
            RepeatWidthPx = click.WidthPx, RepeatHeightPx = click.HeightPx,
            Modifiers = alt ? (ushort)KeyModifiers.Alt : (ushort)0,
            MappingEpoch = PresentedState?.MappingEpoch ?? 0,
            PresentedScrollOffset = PresentedState?.Scrollbar.Offset ?? 0,
            Flags = PresentedState.HasValue ? PointerFlags.CheckScrollOffset : PointerFlags.None
        });
        if (!result.Effects.HasFlag(PointerEffects.Capture)) return false;

        activePointer = id;
        generation = ++pointerGeneration;
        try
        {
            var acquired = tryCapture();
            if (generation != pointerGeneration || !CanHandlePointer)
            {
                acquired?.Dispose();
                return false;
            }
            capture = acquired;
            return capture is not null;
        }
        finally
        {
            if (generation == pointerGeneration && capture is null) CancelPointer();
        }
    }

    internal bool PointerUpdated(uint id, PointerPosition point, bool leftButtonPressed)
    {
        RequireUIThread(uiThread);
        if (id != activePointer || capture is null) return false;
        dragPoint = point;
        return ApplyPointer(new()
        {
            Action = PointerAction.Update, Buttons = leftButtonPressed ? PointerButtons.Left : PointerButtons.None,
            XPx = point.XPx, YPx = point.YPx
        });
    }

    internal void PointerCanceled(uint id)
    {
        RequireUIThread(uiThread);
        if (id == activePointer) CancelPointer();
    }

    private void SyncPointer()
    {
        // Output can evict the anchor or restore scroll room without a mouse move.
        if (activePointer is not null) ApplyPointer(new() { Action = PointerAction.Sync });
    }

    private void CancelPointer()
    {
        SendPointer(new() { Action = PointerAction.Cancel });
        ReleasePointer();
    }

    private void ReleasePointer()
    {
        // ReleasePointerCapture can raise PointerCaptureLost inline. A normal
        // release must not send Cancel, which would erase repeat-click history.
        activePointer = null;
        pointerGeneration++;
        var previous = capture;
        capture = null;
        SetAutoscroll(0);
        previous?.Dispose();
    }

    internal bool PointerWheel(int delta)
    {
        RequireUIThread(uiThread);
        if (!CanHandlePointer) return false;
        return ApplyPointer(new() { Action = PointerAction.Wheel, WheelDelta = delta, WheelLines = pointerPlatform.WheelLines });
    }

    private bool ApplyPointer(in PointerEvent input)
    {
        var result = SendPointer(input);
        if (activePointer is not null)
        {
            if (!result.Effects.HasFlag(PointerEffects.Capture)) ReleasePointer();
            else SetAutoscroll(result.AutoscrollIntervalMs);
        }
        return result.Effects.HasFlag(PointerEffects.Handled);
    }

    private void SetAutoscroll(uint nextMs)
    {
        if (autoscrollIntervalMs == nextMs) return;
        autoscrollIntervalMs = nextMs;
        var generation = ++pointerGeneration;
        autoscroll?.Dispose();
        autoscroll = nextMs == 0 ? null : pointerPlatform.StartTimer(nextMs, () =>
        {
            if (generation != pointerGeneration) return;
            ApplyPointer(new() { Action = PointerAction.AutoscrollTick, XPx = dragPoint.XPx, YPx = dragPoint.YPx });
        });
    }

    private PointerResult SendPointer(in PointerEvent input)
    {
        if (disposed || faulted) return default;
        PointerResult result;
        try { result = surface.Pointer(input); }
        catch (InvalidOperationException) when (faulted || disposed) { return default; }
        Changed(result.Changed);
        return result;
    }
}
