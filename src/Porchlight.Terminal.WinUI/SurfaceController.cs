namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController : IDisposable
{
    private enum Source { Unclaimed, Opening, OpeningDetached, Attached, Detached, OpenFailed }

    private readonly Action<Action> post;
    private readonly object requestSender;
    private readonly SurfaceHandle surface;
    private readonly object gate = new();
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private TerminalCellSize reportedCell;
    private TerminalGridSize reportedGrid;
    // A native gain may precede snapshot adoption or be awaiting host layout callbacks.
    private enum Focus { None, VisualOnly, Publishing, Reported }
    private Focus focus;
    private NativeMethods.FocusResult pendingGain;
    private Action? pendingFocusLoss;
    private ChangedFlags pending;
    private Viewport? viewport;
    private volatile bool disposed;
    private Source source;
    // Ended alone does not distinguish a committed repaint from EOF during priming.
    private volatile bool priming;
    private volatile bool faulted;
    private int streamThread;
    private ITerminalByteSink? sink;
    private TerminalInputMode inputMode = TerminalInputMode.Disabled;

    internal SurfaceController(Action<Action> post, IPresentation? presentation = null,
        SurfaceHandle.MeasureViewport? measureViewport = null, SurfaceHandle.MeasureAppearance? measureAppearance = null,
        IKeyboardLayout? keyboardLayout = null, IPointerPlatform? pointerPlatform = null, object? requestSender = null,
        ICompositionPlatform? compositionPlatform = null)
    {
        this.post = post;
        this.requestSender = requestSender ?? this;
        this.keyboardLayout = keyboardLayout ?? new Win32KeyboardLayout();
        this.pointerPlatform = pointerPlatform ?? new WinUIPointerPlatform();
        this.presentation = presentation;
        this.compositionPlatform = compositionPlatform;
        surface = new SurfaceHandle(Fault, measureViewport ?? NativeMethods.SetViewport,
            measureAppearance ?? NativeMethods.SetAppearance);
        if (presentation is not null) presentation.ScrollRequested += OnScrollRequested;
    }

    internal event EventHandler? StateChanged;
    internal event EventHandler? Faulted;
    internal event EventHandler<TerminalPresentationFailedEventArgs>? PresentationFailed;

    internal TerminalState State
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return surface.State;
            }
        }
    }

    internal string ReadViewportRow(int row)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return surface.ReadViewportRow(row);
        }
    }

    internal ITerminalViewBinding OpenReadOnly(TerminalStreamKind kind = TerminalStreamKind.VtRepaint)
    {
        ChangedFlags changed;
        lock (gate)
        {
            changed = Claim(kind);
            source = Source.Attached;
        }
        Changed(changed);
        return new Binding(this);
    }

    private ChangedFlags Claim(TerminalStreamKind kind)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ThrowIfFaulted();
        if (source != Source.Unclaimed) throw new InvalidOperationException("The terminal already has a byte source.");
        var changed = surface.Begin(kind);
        priming = kind == TerminalStreamKind.VtRepaint;
        return changed;
    }

    internal T Connect<T>(TerminalStreamKind kind, Func<TerminalState, ITerminalViewBinding, T> open)
        where T : class, ITerminalByteSink
    {
        RequireUIThread(uiThread);
        ArgumentNullException.ThrowIfNull(open);
        TerminalState initial;
        ChangedFlags changed;
        lock (gate)
        {
            changed = Claim(kind);
            initial = surface.State;
            source = Source.Opening;
            streamThread = Environment.CurrentManagedThreadId;
        }
        T result;
        try
        {
            result = open(initial, new Binding(this)) ?? throw new InvalidOperationException("Missing terminal sink.");
            var mode = result.InputMode;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                reportedGrid = initial.GridSize;
                if (source == Source.OpeningDetached) source = Source.Detached;
                else
                {
                    inputMode = mode;
                    sink = result;
                    source = Source.Attached;
                    UpdateProgramWrites();
                }
            }
        }
        catch
        {
            Detach();
            lock (gate) source = Source.OpenFailed;
            Fault();
            throw;
        }
        finally { ReleaseStream(); }
        Changed(changed);
        ReconcileViewState();
        return result;
    }

    private enum Operation { Write, Commit, Complete }

    private sealed class Binding(SurfaceController owner) : ITerminalViewBinding
    {
        public void Write(ReadOnlySpan<byte> bytes) => owner.Accept(Operation.Write, bytes);
        public void CommitInitialVt() => owner.Accept(Operation.Commit);
        public void Complete() => owner.Accept(Operation.Complete);
        public void Reset() => owner.Reset();
        public void Dispose() => owner.Detach();
    }

    private void Reset()
    {
        ChangedFlags changed;
        lock (gate)
        {
            if (!WaitForStream()) return;
            // Reset can reopen an ended native stream, so it must not race detach.
            changed = surface.Reset();
            ObserveInputReset();
            if (priming && surface.State.Phase == TerminalPhase.Live) priming = false;
        }
        // Native reset already cancelled the gesture. Workers leave UI teardown
        // to the next dispatch, but a reset on the UI thread must not wait.
        if (Environment.CurrentManagedThreadId == uiThread) ReleasePointer();
        Changed(changed);
    }

    private void Accept(Operation operation, ReadOnlySpan<byte> bytes = default)
    {
        // Reserve delivery through the last synchronous reply. Pin across the gap
        // between dropping gate and entering each generated SafeHandle marshaller.
        ITerminalByteSink? target;
        bool pinned = false;
        lock (gate)
        {
            if (!WaitForStream()) return;
            surface.DangerousAddRef(ref pinned);
            streamThread = Environment.CurrentManagedThreadId;
            target = sink;
        }
        try
        {
            Span<byte> replies = target is null ? default : stackalloc byte[256];
            SurfaceHandle.WriteResult result = default;
            ChangedFlags changed;
            try
            {
                switch (operation)
                {
                    case Operation.Commit:
                        changed = surface.CommitInitialVt();
                        priming = false;
                        break;
                    case Operation.Complete:
                        changed = surface.End(NativeMethods.EndReason.Eof);
                        // Native EOF cancels reporting but preserves the screen.
                        lock (gate)
                        {
                            pendingPaste = null;
                            InvalidateInput();
                        }
                        break;
                    default:
                        result = surface.Write(bytes, replies, out changed);
                        if ((changed & ChangedFlags.InputReset) != 0) lock (gate) ObserveInputReset();
                        break;
                }
            }
            catch (InvalidOperationException) when (IsDetached())
            {
                // Cancellation can win just before native entry or interrupt a restore.
                return;
            }
            Changed(changed);
            if (result.Length == 0) return;
            try
            {
                // The stream reservation owns this Write's entire native queue (at most 64 KiB).
                // Deliver it in one call: UI input never waits for the reservation.
                replies = replies[..(int)result.Length];
                if (result.Remaining != 0)
                {
                    var batch = new byte[checked(replies.Length + (int)result.Remaining)];
                    replies.CopyTo(batch);
                    surface.Drain(batch.AsSpan(replies.Length));
                    replies = batch;
                }
                if (!IsDetached()) target!.SendProtocolReply(replies);
            }
            catch
            {
                Fault();
                throw;
            }
        }
        finally
        {
            surface.DangerousRelease();
            ReleaseStream();
        }
    }

    private bool IsDetached()
    {
        lock (gate) return source == Source.Detached;
    }

    private void ReleaseStream()
    {
        lock (gate)
        {
            streamThread = 0;
            Monitor.PulseAll(gate);
        }
    }

    private bool WaitForStream()
    {
        while (source != Source.Detached && streamThread != 0)
        {
            if (streamThread == Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Cannot re-enter the terminal stream.");
            Monitor.Wait(gate);
        }
        if (source == Source.Detached) return false;
        ThrowIfFaulted();
        return true;
    }

    private void OnScrollRequested(ulong firstRow)
    {
        if (disposed || faulted || PresentedState is null || !IsInputEnabled) return;
        try { ScrollTo(firstRow); }
        catch (InvalidOperationException) when (faulted) { } // A writer retired the stream before the UI teardown ran.
    }

    internal void ScrollTo(ulong firstRow)
    {
        ChangedFlags changed;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfFaulted();
            changed = surface.ScrollTo(firstRow);
        }
        Changed(changed);
    }

    internal void ScrollToTop() => ScrollTo(0);
    internal void ScrollToBottom() => ScrollTo(ulong.MaxValue);
    internal void ScrollBy(long delta)
    {
        ChangedFlags changed;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfFaulted();
            changed = surface.ScrollBy(delta);
        }
        Changed(changed);
    }

    internal TerminalAppearance Appearance { get; private set; } = new();

    internal bool TrySetAppearance(TerminalAppearance appearance)
    {
        RequireUIThread(uiThread);
        ObjectDisposedException.ThrowIf(disposed, this);
        ThrowIfFaulted();
        if (!surface.TrySetAppearance(appearance, out var result))
        {
            PresentationFailed?.Invoke(this, new(false, result.GraphicsHR));
            return false;
        }
        Appearance = appearance;
        NotifyCompositionLayout();
        Changed(result.Changed);
        ReconcileViewState();
        return true;
    }

    internal void SetViewport(Viewport? viewport)
    {
        RequireUIThread(uiThread);
        ObjectDisposedException.ThrowIf(disposed, this);
        // Layout is UI-owned. A worker can retire the stream during DirectWrite measurement.
        if (faulted || viewport is not { WidthPx: > 0, HeightPx: > 0 }) viewport = null;
        if (this.viewport == viewport) return;
        int? measurementFailure = null;
        if (viewport is { } vp)
        {
            try
            {
                if (surface.TrySetViewport(vp, out var result))
                {
                    Changed(result.Changed);
                }
                else measurementFailure = result.GraphicsHR;
            }
            catch (InvalidOperationException) when (faulted) { viewport = null; }
        }
        this.viewport = measurementFailure.HasValue ? null : viewport;
        ReconcileViewState();
        UpdatePresentation(layoutChanged: true);
        NotifyCompositionLayout();
        if (!disposed && measurementFailure is int hr)
        {
            PresentationFailed?.Invoke(this, new(false, hr));
        }
    }

    internal bool IsHidden
    {
        get;
        set
        {
            RequireUIThread(uiThread);
            if (field == value) return;
            field = value;
            ReconcileViewState();
            UpdatePresentation();
        }
    }
    internal bool IsInputEnabled { get; set => SetFocusCondition(ref field, value); } = true;
    internal bool IsWindowActive
    {
        get;
        set
        {
            RequireUIThread(uiThread);
            if (field && !value) lock (gate) pendingPaste = null;
            SetFocusCondition(ref field, value);
            // ObserveActivation also reports root changes without a focus edge. Key-up may have gone to another window.
            PointerModifiersChanged();
        }
    }
    internal bool HasFocus { get; set => SetFocusCondition(ref field, value); }

    private void SetFocusCondition(ref bool condition, bool value)
    {
        RequireUIThread(uiThread);
        if (condition == value) return;
        condition = value;
        ReconcileViewState();
    }

    private bool Visible => !IsHidden && (presentation is null || viewport is not null);
    private bool CanReceiveInput => !disposed && !faulted && Visible && IsInputEnabled;
    private bool EffectiveFocus => CanReceiveInput && IsWindowActive && HasFocus;
    private ITerminalByteSink? WritableSink => inputMode == TerminalInputMode.Disabled ? null : sink;

    // A completed gesture and an approval outlive keyboard focus, but not this screen.
    private void InvalidateScreenInteraction()
    {
        screenGeneration++;
        pendingPaste = null;
    }

    private void InvalidateScreen()
    {
        InvalidateScreenInteraction();
        InvalidateInput();
    }

    private bool TryCommitFocusLoss(out ChangedFlags changed)
    {
        changed = 0;
        var target = sink;
        if (focus == Focus.None || (disposed && target is null)) return true;
        InvalidateInput();
        // A layout callback can revoke a gain before its notification.
        bool reported = focus == Focus.Reported;
        NativeMethods.FocusResult loss = default;
        if (!faulted && !surface.TrySetFocused(false, WritableSink is not null && focus != Focus.Publishing, out loss))
            return false;
        focus = Focus.None;
        pendingGain = default;
        if (target is not null && (reported || loss.ReportLength != 0))
            pendingFocusLoss = () => NotifyFocus(target, false, loss);
        changed = loss.Changed;
        return true;
    }

    private void ReconcileViewState()
    {
        // Capture disposal can restore focus synchronously. Commit the loss
        // first and let even a reentrant notification loop deliver it before gain.
        ChangedFlags changed = 0;
        if (!EffectiveFocus)
        {
            bool committed;
            lock (gate) committed = TryCommitFocusLoss(out changed);
            if (!committed)
            {
                Fault();
                return;
            }
        }
        if (!CanReceiveInput) CancelScreenInteraction();
        else SyncPointer();
        // Commit one notification at a time. Recheck after each host callback:
        // it may synchronously hide, resize, detach or dispose this view. Delay
        // StateChanged until the focus edge is delivered, even with inline post.
        try
        {
            while (true)
            {
                Action? notify;
                lock (gate)
                {
                    notify = NextViewNotification(out var flags);
                    changed |= flags;
                }
                if (notify is null) break;
                notify();
            }
            ReconcileComposition();
        }
        finally { Changed(changed); }
    }

    private Action? NextViewNotification(out ChangedFlags changed)
    {
        changed = 0;
        var target = sink;
        if (disposed && target is null) return null;

        if (pendingFocusLoss is { } loss)
        {
            pendingFocusLoss = null;
            return loss;
        }
        if (EffectiveFocus && focus == Focus.None)
        {
            // Apply the edge before sampling layout. If FINISH won the native
            // lock, the following read necessarily includes the adopted grid.
            if (!surface.TrySetFocused(true, WritableSink is not null, out pendingGain)) return Fault;
            changed = pendingGain.Changed;
            focus = Focus.VisualOnly;
        }

        if (target is null || !Visible || faulted || disposed) return null;
        var state = surface.State;
        if (state.Phase is TerminalPhase.ReadingSnapshot or TerminalPhase.Ready) return null;
        if (focus == Focus.VisualOnly) focus = Focus.Publishing;
        if (state.IsMeasured && state.CellSize != reportedCell)
        {
            var cell = reportedCell = state.CellSize;
            return () => target.OnCellMeasured(cell);
        }
        if (state.GridSize != reportedGrid)
        {
            var grid = reportedGrid = state.GridSize;
            return () => target.OnGridResized(grid);
        }
        if (focus != Focus.Publishing) return null;
        var gain = pendingGain;
        pendingGain = default;
        focus = Focus.Reported;
        return () => NotifyFocus(target, true, gain);
    }

    private static unsafe void NotifyFocus(ITerminalByteSink target, bool focus, NativeMethods.FocusResult result)
        => target.OnFocusChanged(focus, new ReadOnlySpan<byte>(result.Report, result.ReportLength));

    private void ThrowIfFaulted()
    {
        if (faulted) throw new InvalidOperationException("The terminal stream has faulted.");
    }

    private void Fault()
    {
        lock (gate)
        {
            if (faulted) return;
            faulted = true;
            UpdateProgramWrites();
            InvalidateScreen();
        }
        // SurfaceHandle can report a fault inside a locked operation. Only
        // release UI resources inline when no outer stream lock is held.
        if (Environment.CurrentManagedThreadId == uiThread && !Monitor.IsEntered(gate)) ReleasePointer();
        post(() =>
        {
            if (disposed) return;
            viewport = null;
            ReconcileViewState();
            ReleasePresentation();
            if (!disposed) Faulted?.Invoke(this, EventArgs.Empty);
        });
    }

    private void Changed(ChangedFlags flags)
    {
        if (flags == 0) return;
        bool queued;
        lock (gate)
        {
            if (disposed) return;
            queued = pending != 0;
            pending |= flags;
        }
        if (!queued) post(DispatchChanges);
    }

    private void DispatchChanges()
    {
        ChangedFlags flags;
        lock (gate)
        {
            if (disposed) return;
            flags = pending;
            pending = 0;
        }
        if ((flags & (ChangedFlags.GridSize | ChangedFlags.CellSize | ChangedFlags.Stream | ChangedFlags.InputReset)) != 0) ReconcileViewState();
        else if ((flags & (ChangedFlags.State | ChangedFlags.Scrollbar)) != 0) SyncPointer();
        if (disposed) return;
        if ((flags & ChangedFlags.Frame) != 0) UpdatePresentation();
        else if (tick is not null && State.RenderHold) CancelFrame();
        if (disposed) return;
        if ((flags & ChangedFlags.State) != 0) StateChanged?.Invoke(this, EventArgs.Empty);
        if ((flags & ChangedFlags.ClipboardWrite) != 0) DeliverProgramWrite();
    }

    private void Detach()
    {
        bool pinned = false;
        lock (gate)
        {
            // Opening writers must still wait for the factory outcome.
            if (source is not (Source.Opening or Source.Attached)) return;
            surface.DangerousAddRef(ref pinned);
            source = source == Source.Opening ? Source.OpeningDetached : Source.Detached;
            sink = null;
            if (focus != Focus.None) focus = Focus.VisualOnly;
            pendingGain = default;
            pendingFocusLoss = null;
            InvalidateScreen();
            Monitor.PulseAll(gate);
        }
        try
        {
            ProcessPointer(new() { Action = NativeMethods.PointerAction.Cancel });
            var changed = surface.End(NativeMethods.EndReason.Cancel);
            if (Environment.CurrentManagedThreadId == uiThread) ReleasePointer();
            Changed(changed | ChangedFlags.Stream);
        }
        finally { surface.DangerousRelease(); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            InvalidateScreen();
        }
        try
        {
            if (Environment.CurrentManagedThreadId == uiThread) ReconcileViewState();
        }
        finally
        {
            Detach();
            compositionPlatform?.Dispose();
            if (presentation is not null) presentation.ScrollRequested -= OnScrollRequested;
            ReleasePresentation();
            surface.Dispose();
        }
    }
}
