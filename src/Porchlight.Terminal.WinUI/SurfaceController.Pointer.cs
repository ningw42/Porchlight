using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal readonly record struct PointerSample(uint Id, PointerPosition Position,
    PointerButtons Buttons = PointerButtons.None, KeyModifiers Modifiers = 0, bool LeftReleased = false);

internal sealed partial class SurfaceController
{
    private readonly IPointerPlatform pointerPlatform;

    private readonly record struct DetachedCapture(uint? Id, IDisposable? Lease);

    private readonly Registration<TerminalHyperlinkRequestedEventArgs> hyperlink = new();
    private bool linkPress, linkCursor;
    private PointerSample? hover;
    private uint? activePointer;
    private IDisposable? capture;
    private uint? releasingPointer;
    private long pointerGeneration;
    private long screenGeneration;
    private enum PointerCopy { Idle, Staged, ProgramWakeup }
    private PointerCopy pointerCopy;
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

    internal bool CopyOnSelection { get; set; }

    internal event EventHandler<TerminalHyperlinkRequestedEventArgs>? HyperlinkRequested
    {
        add { RequireUIThread(uiThread); hyperlink.Add(value); RefreshLink(); }
        remove
        {
            RequireUIThread(uiThread);
            if (!hyperlink.Remove(value)) return;
            if (linkPress) CancelPointer();
            else if (linkCursor) ApplyPointer(new() { Action = PointerAction.Exit });
        }
    }

    internal bool CanInteractWithScreen => CanReceiveInput && !priming && (presentation is null
        ? State.Phase is TerminalPhase.Live or TerminalPhase.Ended
        : PresentedState is not null);

    private bool CanTargetLinks => hyperlink.Handler is not null && PresentedState is not null;

    private (uint Epoch, ulong Offset)? PresentedMapping => PresentedState is { } state
        ? (state.MappingEpoch, state.Scrollbar.Offset) : null;

    internal bool PointerPressed(PointerSample sample, Action focus, Func<IDisposable?> tryCapture)
    {
        RequireUIThread(uiThread);
        if (activePointer is not null || !CanInteractWithScreen || sample.Buttons is not
            (PointerButtons.Left or PointerButtons.Middle or PointerButtons.Right or PointerButtons.X1 or PointerButtons.X2))
            return false;

        hover = null;
        var generation = pointerGeneration;
        var mapping = PresentedMapping;
        bool StillTargeted() => generation == pointerGeneration && CanInteractWithScreen && mapping == PresentedMapping;
        if (sample.Buttons == PointerButtons.Left && CanTargetLinks)
        {
            var probe = ProcessPointer(LinkEvent(PointerAction.Begin, sample, linkOnly: true));
            if (probe.Result.Effects.HasFlag(PointerEffects.Handled))
            {
                FinishPress(sample, tryCapture, probe, link: true);
                return true; // Even a failed or revoked link capture must not fall back.
            }
            SetLinkCursor(false);
            Changed(probe.Result.Changed);
        }
        else if (linkCursor) ApplyPointer(new() { Action = PointerAction.Exit });
        if (!StillTargeted()) return false;
        // A miss follows normal routing even if focus changes the cell under the pointer.
        if (!HasFocus && sample.Buttons is PointerButtons.Left or PointerButtons.Middle or PointerButtons.Right)
            focus();
        // A layout callback can re-enter before the pending focus gain reaches
        // the sink. Finish publishing it before encoding a click-through press.
        if (EffectiveFocus && this.focus != Focus.Reported) ReconcileViewState();
        var click = pointerPlatform.GetClickMetrics(viewport?.ScaleX ?? 1, viewport?.ScaleY ?? 1);
        if (!StillTargeted()) return false;
        var input = Targeted(PointerAction.Begin, sample);
        input.TimeNs = click.TimeNs;
        input.RepeatIntervalNs = click.IntervalNs;
        input.RepeatWidthPx = click.WidthPx;
        input.RepeatHeightPx = click.HeightPx;
        return FinishPress(sample, tryCapture, ProcessPointer(input), link: false);
    }

    private bool FinishPress(PointerSample sample, Func<IDisposable?> tryCapture, PointerDelivery delivery, bool link)
    {
        var (begin, target, screen, request) = delivery;
        if (!begin.Effects.HasFlag(PointerEffects.Capture))
        {
            using var copy = GuardPointerCopy(begin.Effects);
            InterruptComposition();
            SetLinkCursor(false);
            Changed(begin.Changed);
            request?.Invoke();
            return begin.Effects.HasFlag(PointerEffects.Handled);
        }

        // Even posting the selection change can synchronously re-enter the view.
        linkPress = link;
        activePointer = sample.Id;
        dragPoint = sample.Position;
        var token = ++pointerGeneration;
        bool OwnsPress() => token == pointerGeneration && activePointer == sample.Id;
        IDisposable? acquired = null;
        bool adopted = false;
        try
        {
            InterruptComposition();
            SetLinkCursor(false);
            Changed(begin.Changed);
            if (!OwnsPress() || !CanInteractWithScreen) return false;
            acquired = tryCapture();
            if (acquired is null) return false;
            Status status;
            PointerResult sync;
            lock (gate)
            {
                if (!OwnsPress() || !CanInteractWithScreen) return false;
                status = surface.Pointer(new() { Action = PointerAction.Sync }, out sync);
                if (status == Status.Ok)
                {
                    if (!sync.Effects.HasFlag(PointerEffects.Capture) || sync.MappingEpoch != begin.MappingEpoch)
                        return false;
                    // EOF drops application capture in native Sync but keeps local selection usable.
                    if (screen != screenGeneration || (begin.ByteCount != 0 &&
                        (target is null || !ReferenceEquals(target, WritableSink)))) return false;
                    capture = acquired;
                    adopted = true;
                }
            }
            if (status != Status.Ok)
            {
                PointerFailed(status, sync.Changed);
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
        if (activePointer is null)
        {
            if (sample.Buttons != PointerButtons.None || !CanReceiveInput) return false;
            // Track position during priming, but route nothing until a frame is committed.
            hover = sample;
            if (!CanInteractWithScreen) return false;
            if (!isRelease && !sample.LeftReleased)
                return ApplyPointer(CanTargetLinks
                    ? LinkEvent(PointerAction.Hover, sample) : Targeted(PointerAction.Hover, sample));
        }
        else
        {
            if (sample.Id != activePointer || !CanInteractWithScreen) return false;
            if (capture is null)
            {
                // A staged link can lose its press cell, but cannot activate before capture succeeds.
                if (isRelease || sample.LeftReleased || sample.Buttons == PointerButtons.None) CancelPointer();
                else if (linkPress) return ApplyPointer(FromSample(PointerAction.Update, sample));
                return false;
            }
            dragPoint = sample.Position;
            // Capture release may itself cause exit or a new press.
            if (sample.Buttons == PointerButtons.None && (isRelease || sample.LeftReleased)) hover = sample;
        }
        var input = linkPress && sample.LeftReleased && CanTargetLinks
            ? LinkEvent(PointerAction.Update, sample) : FromSample(PointerAction.Update, sample);
        // A move can reconcile a missing button, but only a real release may copy.
        if (sample.LeftReleased && CopyOnSelection) input.Flags |= PointerFlags.CopyOnSelection;
        var handled = ApplyPointer(input);
        RefreshLink();
        return handled;
    }

    // Re-entry with no buttons reconciles an outside release without reporting a hover.
    internal void PointerEntered(PointerSample sample)
    {
        RequireUIThread(uiThread);
        if (sample.Buttons != PointerButtons.None || activePointer is not null || !CanReceiveInput) return;
        EndUncapturedChord();
        hover = sample;
        RefreshLink();
    }

    internal void PointerModifiersChanged()
    {
        RequireUIThread(uiThread);
        if (hover is not { } sample || !CanReceiveInput) return;
        var mods = keyboardLayout.ReadModifiers().Modifiers();
        if (sample.Modifiers == mods) return;
        hover = sample with { Modifiers = mods };
        RefreshLink();
    }

    private void RefreshLink()
    {
        if (hover is { } sample && activePointer is null && CanTargetLinks && CanInteractWithScreen)
            ApplyPointer(LinkEvent(PointerAction.Hover, sample, linkOnly: true));
    }

    private void SetLinkCursor(bool hand)
    {
        if (linkCursor == hand) return;
        linkCursor = hand;
        pointerPlatform.SetLinkCursor(hand);
    }

    private void EndUncapturedChord()
    {
        if (activePointer is null && CanInteractWithScreen) ApplyPointer(new() { Action = PointerAction.Update });
    }

    internal void PointerExited(uint id)
    {
        RequireUIThread(uiThread);
        if (hover?.Id == id) hover = null;
        if (activePointer is null || activePointer == id) ApplyPointer(new() { Action = PointerAction.Exit });
    }

    internal void PointerCanceled(uint id, bool captureLost = false)
    {
        RequireUIThread(uiThread);
        if (id == releasingPointer) return;
        if (id == activePointer) CancelPointer();
        else if (!captureLost) EndUncapturedChord();
    }

    private void SyncPointer()
    {
        // Output can evict the anchor or restore scroll room without a mouse move.
        if (activePointer is not null) ApplyPointer(new() { Action = PointerAction.Sync });
        else if (linkCursor) RefreshLink();
    }

    private void CancelScreenInteraction()
    {
        lock (gate) InvalidateScreenInteraction();
        CancelPointer();
    }

    private void CancelPointer()
    {
        var generation = pointerGeneration;
        try { Changed(ProcessPointer(new() { Action = PointerAction.Cancel }).Result.Changed); }
        finally { if (generation == pointerGeneration) ReleasePointer(); }
    }

    // WinUI capture belongs to the pointer, not to a particular press. Disposing
    // a superseded lease must not physically release its replacement.
    internal IDisposable CaptureLease(uint id, Action release) => new PointerLease(() =>
    {
        if (id != activePointer || capture is null) release();
    });

    private void ReleasePointer()
    {
        hover = null;
        var previous = DetachCapture();
        try { SetLinkCursor(false); }
        finally { DisposeCapture(previous); }
    }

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
        linkPress = false;
        pointerGeneration++;
        capture = null;
        SetAutoscroll(0);
        return previous;
    }

    private static PointerEvent FromSample(PointerAction action, PointerSample sample) => new()
    {
        Action = action, XPx = sample.Position.XPx, YPx = sample.Position.YPx,
        Modifiers = (ushort)sample.Modifiers, Buttons = sample.Buttons
    };

    private PointerEvent Targeted(PointerAction action, PointerSample sample)
    {
        var input = FromSample(action, sample);
        if (PresentedMapping is { } mapping)
        {
            input.MappingEpoch = mapping.Epoch;
            input.PresentedScrollOffset = mapping.Offset;
            input.Flags = PointerFlags.CheckScrollOffset;
        }
        return input;
    }

    private PointerEvent LinkEvent(PointerAction action, PointerSample sample, bool linkOnly = false)
    {
        var input = Targeted(action, sample);
        input.PresentedRevision = PresentedState!.Value.Revision;
        input.Flags |= PointerFlags.AllowLink;
        if (linkOnly) input.Flags |= PointerFlags.LinkOnly;
        return input;
    }

    internal bool PointerWheel(PointerSample sample, int delta, bool horizontal)
    {
        RequireUIThread(uiThread);
        if (!CanInteractWithScreen || (activePointer is not null && sample.Id != activePointer)) return false;
        if (activePointer is not null && capture is null)
        {
            if (!linkPress) return false;
            CancelPointer();
            return true;
        }
        var input = Targeted(PointerAction.Wheel, sample);
        input.Buttons = PointerButtons.None; // Only captured updates diff held buttons.
        input.WheelDelta = delta;
        input.WheelLines = pointerPlatform.WheelLines;
        if (horizontal) input.Flags |= PointerFlags.Horizontal;
        return ApplyPointer(input);
    }

    private bool ApplyPointer(PointerEvent input)
    {
        var (result, target, _, request) = ProcessPointer(input);
        using var copy = GuardPointerCopy(result.Effects);
        DetachedCapture previous = default;
        try
        {
            if (activePointer is not null)
            {
                if (!result.Effects.HasFlag(PointerEffects.Capture)) previous = DetachCapture();
                else if (capture is not null) SetAutoscroll(result.AutoscrollIntervalMs);
            }
            SetLinkCursor(result.Effects.HasFlag(PointerEffects.LinkHover));
            Changed(result.Changed);
            if (result.ByteCount != 0) SurfaceHandle.DeliverPointerReport(target!, result);
        }
        finally { DisposeCapture(previous); }
        request?.Invoke();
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

    private readonly record struct PointerDelivery(PointerResult Result, ITerminalByteSink? Target, long Screen, Action? Request);

    private PointerDelivery ProcessPointer(PointerEvent input)
    {
        Status status;
        PointerResult result;
        lock (gate)
        {
            var target = WritableSink;
            if (disposed || (faulted && input.Action != PointerAction.DiscardFrame)) return default;
            if (target is not null && input.Action is
                PointerAction.Begin or PointerAction.Update or PointerAction.Hover or PointerAction.Wheel)
                input.Flags |= PointerFlags.AllowReport;
            if (input.Action == PointerAction.Begin && input.Buttons == PointerButtons.Right)
            {
                if (CopyOnSelection) input.Flags |= PointerFlags.CopyOnSelection;
                if (paste.Handler is not null && target is not null && EffectiveFocus) input.Flags |= PointerFlags.AllowPaste;
            }
            if (clipboard.Handler is not null && input.Action is PointerAction.Begin or PointerAction.Update)
                input.Flags |= PointerFlags.AllowCopy;
            status = surface.Pointer(input, out result);
            if (status == Status.Ok)
            {
                Action? request = null;
                if (result.Effects.HasFlag(PointerEffects.Paste)) request = StagePointerPaste(input);
                else if ((result.Effects & (PointerEffects.Copy | PointerEffects.Link)) != 0)
                {
                    var kind = result.Effects.HasFlag(PointerEffects.Link) ? RequestKind.Link : RequestKind.PointerCopy;
                    status = surface.TakeRequest(kind, out var disposition, out var text);
                    if (status == Status.Ok && disposition == RequestDisposition.Text)
                        request = kind == RequestKind.Link ? StageHyperlink(text, input) : StagePointerCopy(text);
                }
                // A failed take cannot replay the gesture. Still reconcile capture and state.
                if (status != Status.Faulted) return new(result, target, screenGeneration, request);
            }
        }
        PointerFailed(status, result.Changed);
        return default;
    }

    // A capture release or selection notification can pump the UI queue. Leave
    // newer program data on the surface until the outermost copy has finished.
    private IDisposable? GuardPointerCopy(PointerEffects effects)
    {
        if (!effects.HasFlag(PointerEffects.Copy) || pointerCopy != PointerCopy.Idle) return null;
        pointerCopy = PointerCopy.Staged;
        return new PointerLease(() =>
        {
            bool wake = pointerCopy == PointerCopy.ProgramWakeup;
            pointerCopy = PointerCopy.Idle;
            if (wake) DeliverProgramWrite();
        });
    }

    // Drain before any state notification, timer teardown or capture release can re-enter.
    private Action StagePointerCopy(string text)
    {
        var lifetime = (Generation: screenGeneration, Registration: clipboard.Version);
        return () =>
        {
            lock (gate)
                if (lifetime.Registration != clipboard.Version || lifetime.Generation != screenGeneration || !CanInteractWithScreen) return;
            clipboard.Handler?.Invoke(requestSender, new(TerminalClipboardWriteOrigin.User, text));
        };
    }

    private Action StageHyperlink(string uri, PointerEvent input)
    {
        // Bind to the release sample, not a fresh epoch a worker could already have reset.
        var lifetime = (Screen: screenGeneration, Registration: hyperlink.Version);
        return () =>
        {
            lock (gate)
            {
                if (!CanInteractWithScreen || lifetime.Screen != screenGeneration || lifetime.Registration != hyperlink.Version) return;
                var live = surface.State;
                if (live.RenderHold || input.MappingEpoch != live.MappingEpoch || input.PresentedScrollOffset != live.Scrollbar.Offset) return;
            }
            hyperlink.Handler?.Invoke(requestSender, new(uri));
        };
    }

    private Action StagePointerPaste(PointerEvent input)
    {
        var shift = (input.Modifiers & (ushort)KeyModifiers.Shift) != 0;
        var lifetime = new PasteLifetime(inputGeneration, paste.Version, surface.ResetEpoch);
        return () => RequestPaste(lifetime.Generation, shift, TerminalPasteTrigger.SecondaryClick, lifetime);
    }

    private void PointerFailed(Status status, ChangedFlags changed)
    {
        if (status == Status.Faulted)
        {
            Fault();
            return;
        }
        // Invalid arguments reject the sample without touching the gesture.
        // Other failures cancel it, possibly after a wheel or tick moved history.
        if (status != Status.InvalidArgument)
        {
            try
            {
                if (Environment.CurrentManagedThreadId == uiThread) ReleasePointer();
                else changed |= ChangedFlags.Stream; // Worker detach: reconcile capture on the UI thread.
            }
            finally { Changed(changed); }
        }
        throw SurfaceHandle.Error(status);
    }
}
