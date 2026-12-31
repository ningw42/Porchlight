using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal readonly record struct PointerSample(uint Id, PointerPosition Position,
    PointerButtons Buttons = PointerButtons.None, KeyModifiers Modifiers = 0);

internal sealed partial class SurfaceController
{
    private readonly IPointerPlatform pointerPlatform;

    private readonly record struct DetachedCapture(uint? Id, IDisposable? Lease);

    private uint? activePointer;
    private IDisposable? capture;
    private uint? releasingPointer;
    private long pointerGeneration;
    private long pointerTransportGeneration;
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

    private (uint Epoch, ulong Offset)? PresentedMapping => PresentedState is { } state
        ? (state.MappingEpoch, state.Scrollbar.Offset) : null;

    internal bool PointerPressed(PointerSample sample, Action focus, Func<IDisposable?> tryCapture)
    {
        RequireUIThread(uiThread);
        if (activePointer is not null || !CanHandlePointer || sample.Buttons is not
            (PointerButtons.Left or PointerButtons.Middle or PointerButtons.Right or PointerButtons.X1 or PointerButtons.X2))
            return false;

        var generation = pointerGeneration;
        var mapping = PresentedMapping;
        if (!HasFocus && sample.Buttons is PointerButtons.Left or PointerButtons.Middle or PointerButtons.Right)
            focus();
        var click = pointerPlatform.GetClickMetrics(viewport?.ScaleX ?? 1, viewport?.ScaleY ?? 1);
        if (generation != pointerGeneration || !CanHandlePointer || mapping != PresentedMapping) return false;
        var input = Targeted(PointerAction.Begin, sample);
        input.TimeNs = click.TimeNs;
        input.RepeatIntervalNs = click.IntervalNs;
        input.RepeatWidthPx = click.WidthPx;
        input.RepeatHeightPx = click.HeightPx;
        var begin = ProcessPointer(input, out var target, out var transport);
        if (!begin.Effects.HasFlag(PointerEffects.Capture))
        {
            Changed(begin.Changed);
            return begin.Effects.HasFlag(PointerEffects.Handled);
        }

        // Even posting the selection change can synchronously re-enter the view.
        activePointer = sample.Id;
        dragPoint = sample.Position;
        var token = ++pointerGeneration;
        bool OwnsPress() => token == pointerGeneration && activePointer == sample.Id;
        IDisposable? acquired = null;
        bool adopted = false;
        try
        {
            Changed(begin.Changed);
            if (!OwnsPress() || !CanHandlePointer) return false;
            acquired = tryCapture();
            if (acquired is null) return false;
            lock (gate)
            {
                if (!OwnsPress() || !CanHandlePointer) return false;
                if (surface.TryPointer(new() { Action = PointerAction.Sync }, out var sync))
                {
                    if (!sync.Effects.HasFlag(PointerEffects.Capture) || sync.MappingEpoch != begin.MappingEpoch)
                        return false;
                    // Only staged app bytes require a writable transport. Local
                    // selection can even survive EOF during capture acquisition.
                    if (begin.ByteCount != 0 && (target is null || !ReferenceEquals(target, PointerSink) ||
                        transport != pointerTransportGeneration)) return false;
                    capture = acquired;
                    adopted = true;
                }
            }
            if (!adopted)
            {
                Fault();
                return false;
            }
        }
        finally
        {
            if (!adopted)
            {
                try { if (OwnsPress()) CancelPointer(); }
                finally { DisposeCapture(new(sample.Id, acquired)); }
            }
        }
        if (begin.ByteCount != 0) SurfaceHandle.DeliverPointerReport(target!, begin);
        return true;
    }

    internal bool PointerUpdated(PointerSample sample, bool isRelease)
    {
        RequireUIThread(uiThread);
        if (!CanHandlePointer) return false;
        if (activePointer is null)
            return !isRelease && sample.Buttons == PointerButtons.None && ApplyPointer(Targeted(PointerAction.Hover, sample));
        if (sample.Id != activePointer) return false;
        if (capture is null)
        {
            // Never commit a staged press whose release arrived during acquisition.
            if (isRelease || sample.Buttons == PointerButtons.None) CancelPointer();
            return false;
        }
        dragPoint = sample.Position;
        return ApplyPointer(new()
        {
            Action = PointerAction.Update, Buttons = sample.Buttons, Modifiers = (ushort)sample.Modifiers,
            XPx = dragPoint.XPx, YPx = dragPoint.YPx
        });
    }

    internal void PointerExited(uint id)
    {
        RequireUIThread(uiThread);
        if (activePointer is null || activePointer == id) ApplyPointer(new() { Action = PointerAction.Exit });
    }

    internal void PointerCanceled(uint id)
    {
        RequireUIThread(uiThread);
        if (id == activePointer && id != releasingPointer) CancelPointer();
    }

    private void SyncPointer()
    {
        // Output can evict the anchor or restore scroll room without a mouse move.
        if (activePointer is not null) ApplyPointer(new() { Action = PointerAction.Sync });
    }

    private void CancelPointer()
    {
        ProcessPointer(new() { Action = PointerAction.Cancel }, out _, out _);
        ReleasePointer();
    }

    // WinUI capture belongs to the pointer, not to a particular press. Disposing
    // a superseded lease must not physically release its replacement.
    internal IDisposable CaptureLease(uint id, Action release) => new PointerLease(() =>
    {
        if (id != activePointer || capture is null) release();
    });

    private void ReleasePointer() => DisposeCapture(DetachCapture());

    private void DisposeCapture(DetachedCapture previous)
    {
        if (previous.Lease is null) return;
        // ReleasePointerCapture can raise PointerCaptureLost inline, even after
        // a reentrant sink has already captured the same mouse for a new press.
        var outer = releasingPointer;
        releasingPointer = previous.Id;
        try { previous.Lease.Dispose(); }
        finally { releasingPointer = outer; }
    }

    private DetachedCapture DetachCapture()
    {
        var previous = new DetachedCapture(activePointer, capture);
        activePointer = null;
        pointerGeneration++;
        capture = null;
        SetAutoscroll(0);
        return previous;
    }

    private PointerEvent Targeted(PointerAction action, PointerSample sample) => new()
    {
        Action = action, XPx = sample.Position.XPx, YPx = sample.Position.YPx,
        Modifiers = (ushort)sample.Modifiers, Buttons = sample.Buttons,
        MappingEpoch = PresentedState?.MappingEpoch ?? 0,
        PresentedScrollOffset = PresentedState?.Scrollbar.Offset ?? 0,
        Flags = PresentedState.HasValue ? PointerFlags.CheckScrollOffset : PointerFlags.None
    };

    internal bool PointerWheel(PointerSample sample, int delta, bool horizontal)
    {
        RequireUIThread(uiThread);
        if (!CanHandlePointer || (activePointer is not null && (sample.Id != activePointer || capture is null)))
            return false;
        var input = Targeted(PointerAction.Wheel, sample);
        input.Buttons = PointerButtons.None; // Only captured updates diff held buttons.
        input.WheelDelta = delta;
        input.WheelLines = pointerPlatform.WheelLines;
        if (horizontal) input.Flags |= PointerFlags.Horizontal;
        return ApplyPointer(input);
    }

    private ITerminalByteSink? PointerSink => inputMode == TerminalInputMode.Disabled ? null : sink;

    private bool ApplyPointer(PointerEvent input)
    {
        var result = ProcessPointer(input, out var target, out _);
        DetachedCapture previous = default;
        try
        {
            if (activePointer is not null)
            {
                if (!result.Effects.HasFlag(PointerEffects.Capture)) previous = DetachCapture();
                else if (capture is not null) SetAutoscroll(result.AutoscrollIntervalMs);
            }
            Changed(result.Changed);
            if (result.ByteCount != 0) SurfaceHandle.DeliverPointerReport(target!, result);
            return result.Effects.HasFlag(PointerEffects.Handled);
        }
        finally { DisposeCapture(previous); }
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

    private PointerResult ProcessPointer(PointerEvent input, out ITerminalByteSink? target, out long transport)
    {
        lock (gate)
        {
            transport = pointerTransportGeneration;
            target = PointerSink;
            if (disposed || faulted) return default;
            if (target is not null && input.Action is
                PointerAction.Begin or PointerAction.Update or PointerAction.Hover or PointerAction.Wheel)
                input.Flags |= PointerFlags.AllowReport;
            if (surface.TryPointer(input, out var result)) return result;
        }
        Fault();
        return default;
    }
}
