namespace Porchlight.Terminal.WinUI;

internal sealed partial class SurfaceController : IDisposable
{
    private enum Source { Unclaimed, Opening, OpeningDetached, Attached, Detached, OpenFailed }

    private readonly Action<Action> post;
    private readonly SurfaceHandle surface;
    private readonly object gate = new();
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private TerminalCellSize reportedCell;
    private TerminalGridSize reportedGrid;
    private bool reportedFocus;
    private ChangedFlags pending;
    private Viewport? viewport;
    private volatile bool disposed;
    private Source source;
    // Ended alone does not distinguish a committed repaint from EOF during priming.
    private volatile bool priming;
    private volatile bool faulted;
    private int streamThread;
    private ITerminalByteSink? sink;

    internal SurfaceController(Action<Action> post, IPresentation? presentation = null,
        SurfaceHandle.MeasureViewport? measureViewport = null, SurfaceHandle.MeasureAppearance? measureAppearance = null,
        IKeyboardLayout? keyboardLayout = null)
    {
        this.post = post;
        this.keyboardLayout = keyboardLayout ?? new Win32KeyboardLayout();
        this.presentation = presentation;
        surface = new SurfaceHandle(Fault, measureViewport ?? NativeMethods.SetViewport,
            measureAppearance ?? NativeMethods.SetAppearance);
        surface.SetFocused(false);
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
        lock (gate)
        {
            var changed = Claim(kind);
            source = Source.Attached;
            Changed(changed);
            return new Binding(this);
        }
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
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                reportedGrid = initial.GridSize;
                if (source == Source.OpeningDetached) source = Source.Detached;
                else
                {
                    sink = result;
                    source = Source.Attached;
                }
                Changed(changed);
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
        ReportViewState();
        return result;
    }

    private enum Operation { Write, Commit, Complete, Reset }

    private sealed class Binding(SurfaceController owner) : ITerminalViewBinding
    {
        public void Write(ReadOnlySpan<byte> bytes) => owner.Accept(Operation.Write, bytes);
        public void CommitInitialVt() => owner.Accept(Operation.Commit);
        public void Complete() => owner.Accept(Operation.Complete);
        public void Reset() => owner.Accept(Operation.Reset);
        public void Dispose() => owner.Detach();
    }

    private void Accept(Operation operation, ReadOnlySpan<byte> bytes = default)
    {
        // Reserve delivery through the last synchronous reply. Pin across the gap
        // between dropping gate and entering each generated SafeHandle marshaller.
        ITerminalByteSink? target;
        bool pinned = false;
        lock (gate)
        {
            WaitForStream();
            if (source == Source.Detached) return;
            ThrowIfFaulted();
            // Reset can reopen an ended native stream, so it must not race detach.
            // It rejects incomplete snapshots immediately and never waits for bytes.
            if (operation == Operation.Reset)
            {
                Changed(surface.Reset());
                InvalidateInput();
                if (priming && surface.State.Phase == TerminalPhase.Live) priming = false;
                return;
            }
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
                        InvalidateInput();
                        break;
                    default:
                        result = surface.Write(bytes, replies, out changed);
                        break;
                }
            }
            catch (InvalidOperationException) when (IsDetached())
            {
                // Cancellation can win just before native entry or interrupt a restore.
                return;
            }
            lock (gate) Changed(changed);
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

    private void WaitForStream()
    {
        while (source != Source.Detached && streamThread != 0)
        {
            if (streamThread == Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Cannot re-enter the terminal stream.");
            Monitor.Wait(gate);
        }
    }

    private void OnScrollRequested(ulong firstRow)
    {
        if (disposed || faulted || PresentedState is null || !IsInputEnabled) return;
        try { ScrollTo(firstRow); }
        catch (InvalidOperationException) when (faulted) { } // A writer retired the stream before the UI teardown ran.
    }

    internal void ScrollTo(ulong firstRow)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfFaulted();
            Changed(surface.ScrollTo(firstRow));
        }
    }

    internal void ScrollToTop() => ScrollTo(0);
    internal void ScrollToBottom() => ScrollTo(ulong.MaxValue);
    internal void ScrollBy(long delta)
    {
        var bar = State.Scrollbar;
        var row = (Int128)bar.Offset + delta;
        ScrollTo(row <= 0 ? 0 : row >= bar.Maximum ? ulong.MaxValue : (ulong)row);
    }

    internal TerminalAppearance Appearance { get; private set; } = new();

    internal bool TrySetAppearance(TerminalAppearance appearance)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ThrowIfFaulted();
        if (!surface.TrySetAppearance(appearance, out var result))
        {
            PresentationFailed?.Invoke(this, new(false, result.GraphicsHR));
            return false;
        }
        Appearance = appearance;
        lock (gate) Changed(result.Changed);
        ReportViewState();
        return true;
    }

    internal void SetViewport(Viewport? viewport)
    {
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
                    lock (gate) Changed(result.Changed);
                }
                else measurementFailure = result.GraphicsHR;
            }
            catch (InvalidOperationException) when (faulted) { viewport = null; }
        }
        this.viewport = measurementFailure.HasValue ? null : viewport;
        if (this.viewport is null && presentation is not null) InvalidateInput();
        UpdatePresentation(layoutChanged: true);
        if (measurementFailure is int hr)
        {
            PresentationFailed?.Invoke(this, new(false, hr));
            return;
        }
        ReportViewState();
    }

    internal TerminalInputMode InputMode
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateInput();
        }
    } = TerminalInputMode.Disabled;

    internal bool IsHidden
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (value) InvalidateInput();
            UpdatePresentation();
            ReportViewState();
        }
    }
    internal bool IsInputEnabled
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (!value) InvalidateInput();
            ReportViewState();
        }
    } = true;
    internal bool IsWindowActive { get; set { field = value; FocusChanged(); } }
    internal bool HasFocus { get; set { field = value; FocusChanged(); } }

    private void FocusChanged()
    {
        lock (gate)
        {
            if (disposed || faulted) return;
            if (!HasFocus || !IsWindowActive) InvalidateInput();
            try { Changed(surface.SetFocused(HasFocus && IsWindowActive)); }
            catch (InvalidOperationException) when (faulted) { return; }
        }
        ReportViewState();
    }

    private void ReportViewState()
    {
        // Re-evaluate after every callback: the host may detach, hide, or change layout again.
        while (true)
        {
            Action notify;
            lock (gate)
            {
                if (sink is not { } target || faulted) return;
                // A collapsed panel has no current measurement until the reveal layout settles.
                bool visible = !IsHidden && (presentation is null || viewport is not null);
                var state = surface.State;
                if (state.Phase is TerminalPhase.ReadingSnapshot or TerminalPhase.Ready) return;
                if (visible && state.IsMeasured && state.CellSize != reportedCell)
                {
                    var cell = reportedCell = state.CellSize;
                    notify = () => target.OnCellMeasured(cell);
                }
                else if (visible && state.GridSize != reportedGrid)
                {
                    var grid = reportedGrid = state.GridSize;
                    notify = () => target.OnGridResized(grid);
                }
                else
                {
                    bool focus = visible && IsInputEnabled && IsWindowActive && HasFocus;
                    if (focus == reportedFocus) return;
                    reportedFocus = focus;
                    notify = () => target.OnFocusChanged(focus);
                }
            }
            notify();
        }
    }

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
            InvalidateInput();
        }
        post(() =>
        {
            if (disposed) return;
            viewport = null;
            ReleasePresentation();
            Faulted?.Invoke(this, EventArgs.Empty);
        });
    }

    private void Changed(ChangedFlags flags)
    {
        if (disposed || flags == 0) return;
        bool queued = pending != 0;
        pending |= flags;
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
        if ((flags & (ChangedFlags.GridSize | ChangedFlags.CellSize | ChangedFlags.Stream)) != 0) ReportViewState();
        if (disposed) return;
        if ((flags & ChangedFlags.Frame) != 0) UpdatePresentation();
        else if (tick is not null && State.RenderHold) CancelFrame();
        if (disposed) return;
        if ((flags & ChangedFlags.State) != 0) StateChanged?.Invoke(this, EventArgs.Empty);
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
            InvalidateInput();
            Monitor.PulseAll(gate);
        }
        try
        {
            var changed = surface.End(NativeMethods.EndReason.Cancel);
            lock (gate) Changed(changed);
        }
        finally { surface.DangerousRelease(); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            InvalidateInput();
        }
        Detach();
        if (presentation is not null) presentation.ScrollRequested -= OnScrollRequested;
        ReleasePresentation();
        surface.Dispose();
    }
}
