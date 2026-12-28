namespace Porchlight.Terminal.WinUI;

internal sealed class SurfaceController : IDisposable
{
    private enum Source { Unclaimed, Direct, Opening, OpeningDetached, Attached, Detached, OpenFailed }

    private readonly Action<Action> post;
    private readonly SurfaceHandle surface;
    private readonly object gate = new();
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private TerminalCellSize reportedCell;
    private TerminalGridSize reportedGrid;
    private bool reportedFocus;
    private ChangedFlags pending;
    private readonly IPresentation? presentation;
    private IPresentationLease? lease;
    private IDisposable? tick;
    private bool force;
    private bool recovering;
    private int presentationEpoch;
    private Viewport? viewport;
    private volatile bool disposed;
    private Source source;
    private bool faulted;
    private int streamThread;
    private ITerminalByteSink? sink;

    internal SurfaceController(Action<Action> post, IPresentation? presentation = null)
    {
        this.post = post;
        this.presentation = presentation;
        surface = new SurfaceHandle(Fault);
        surface.SetFocused(false);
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

    internal void Write(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfFaulted();
            if (source is not (Source.Unclaimed or Source.Direct))
                throw new InvalidOperationException("Use the connected binding.");
            if (bytes.IsEmpty) return;
            source = Source.Direct;
            surface.Write(bytes, default, out var changed);
            Changed(changed);
        }
    }

    internal T Connect<T>(Func<TerminalState, ITerminalViewBinding, T> open) where T : class, ITerminalByteSink
    {
        TerminalState initial;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(open);
            ThrowIfFaulted();
            if (source != Source.Unclaimed) throw new InvalidOperationException("The terminal already has a byte source.");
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
            }
        }
        catch
        {
            lock (gate)
            {
                source = Source.OpenFailed;
                Fault();
            }
            throw;
        }
        finally { ReleaseStream(); }
        ReportViewState();
        return result;
    }

    private sealed class Binding(SurfaceController owner) : ITerminalViewBinding
    {
        public void WriteVt(ReadOnlySpan<byte> bytes) => owner.Accept(bytes, false);
        public void Reset() => owner.Accept(default, true);
        public void Dispose() => owner.Detach();
    }

    private void Accept(ReadOnlySpan<byte> bytes, bool reset)
    {
        // Reserve the stream across all drains, but release the gate before
        // calling the host. State reads and teardown never wait on host code.
        lock (gate)
        {
            WaitForStream();
            if (source == Source.Detached) return;
            ThrowIfFaulted();
            streamThread = Environment.CurrentManagedThreadId;
        }
        try
        {
            Span<byte> replies = stackalloc byte[256];
            bool drain = false;
            do
            {
                SurfaceHandle.WriteResult result;
                ITerminalByteSink target;
                lock (gate)
                {
                    if (source == Source.Detached) return;
                    if (reset)
                    {
                        Changed(surface.Reset());
                        return;
                    }
                    target = sink!;
                    if (drain) result = surface.Drain(replies);
                    else
                    {
                        result = surface.Write(bytes, replies, out var changed);
                        Changed(changed);
                    }
                }
                if (result.Length != 0) target.SendProtocolReply(replies[..(int)result.Length]);
                drain = result.Remaining != 0;
            } while (drain);
        }
        catch
        {
            lock (gate) Fault();
            throw;
        }
        finally { ReleaseStream(); }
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

    internal void Reset()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            WaitForStream();
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfFaulted();
            Changed(surface.Reset());
        }
    }

    internal void SetViewport(Viewport? viewport)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfFaulted();
            if (viewport is not { WidthPx: > 0, HeightPx: > 0 }) viewport = null;
            if (this.viewport == viewport) return;
            if (viewport is { } vp) Changed(surface.SetViewport(vp));
            this.viewport = viewport;
        }
        UpdatePresentation();
        ReportViewState();
    }

    private void UpdatePresentation()
    {
        if (disposed || IsHidden || viewport is null)
        {
            recovering = false;
            ReleasePresentation();
        }
        else if (lease is null && !recovering && presentation is not null)
        {
            if (OpenLease()) RequestFrame();
        }
    }

    private bool OpenLease()
    {
        try
        {
            lease = presentation!.Open();
            force = true;
            return true;
        }
        catch (Exception error)
        {
            FailPresentation(NativeMethods.Status.RenderFailed, error.HResult);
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
            var result = lease!.Present(surface, force);
            if (epoch != presentationEpoch) return;
            if (result.Status != NativeMethods.Status.Ok)
            {
                FailPresentation(result.Status, result.HResult);
            }
            else if (result.Outcome == NativeMethods.FrameOutcome.Drawn)
            {
                force = recovering = false;
            }
        });
    }

    private void FailPresentation(NativeMethods.Status status, int hresult)
    {
        ReleasePresentation();
        if (status == NativeMethods.Status.DeviceLost && !recovering)
        {
            recovering = true;
            RequestFrame();
            return;
        }
        var lost = recovering || status == NativeMethods.Status.DeviceLost;
        recovering = false;
        PresentationFailed?.Invoke(this, new(lost, hresult));
    }

    internal TerminalInputMode InputMode { get; set; } = TerminalInputMode.Vt;
    internal bool IsHidden
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdatePresentation();
            ReportViewState();
        }
    }
    internal bool IsInputEnabled { get; set { field = value; ReportViewState(); } } = true;
    internal bool IsWindowActive { get; set { field = value; FocusChanged(); } }
    internal bool HasFocus { get; set { field = value; FocusChanged(); } }

    private void FocusChanged()
    {
        lock (gate)
        {
            if (disposed || faulted) return;
            Changed(surface.SetFocused(HasFocus && IsWindowActive));
        }
        ReportViewState();
    }

    private void ReportViewState()
    {
        ITerminalByteSink target;
        TerminalCellSize cell;
        TerminalGridSize grid;
        bool focus;
        lock (gate)
        {
            if (sink is null || faulted) return;
            target = sink;
            cell = surface.State.CellSize;
            if (IsHidden || cell == reportedCell) cell = default;
            else reportedCell = cell;
        }
        if (cell != default) target.OnCellMeasured(cell);
        // A callback may detach, dispose, hide, or even change the layout again.
        lock (gate)
        {
            if (sink is null || faulted) return;
            grid = surface.State.GridSize;
            if (IsHidden || grid == reportedGrid) grid = default;
            else reportedGrid = grid;
        }
        if (grid != default) target.OnGridResized(grid);
        lock (gate)
        {
            if (sink is null || faulted) return;
            focus = !IsHidden && IsInputEnabled && IsWindowActive && HasFocus;
            if (focus == reportedFocus) return;
            reportedFocus = focus;
        }
        target.OnFocusChanged(focus);
    }

    internal void SendKey(KeyEvent key, ReadOnlySpan<byte> text = default) => SendInput(key, text);
    internal void SendPaste(ReadOnlySpan<byte> text) => SendInput(null, text);

    private void SendInput(KeyEvent? key, ReadOnlySpan<byte> text)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
            throw new InvalidOperationException("User input requires the UI thread.");
        ITerminalByteSink target;
        byte[] encoded;
        lock (gate)
        {
            if (sink is null || faulted || IsHidden || !IsInputEnabled || InputMode == TerminalInputMode.Disabled) return;
            target = sink;
            encoded = key.HasValue
                ? surface.EncodeKey(key.Value, text, InputMode == TerminalInputMode.Win32WhenRequested)
                : surface.EncodePaste(text);
        }
        if (encoded.Length != 0) target.SendUserInput(encoded);
    }

    private void ThrowIfFaulted()
    {
        if (faulted) throw new InvalidOperationException("The terminal stream has faulted.");
    }

    private void Fault()
    {
        if (faulted) return;
        faulted = true;
        post(() => { if (!disposed) Faulted?.Invoke(this, EventArgs.Empty); });
    }

    private void Changed(ChangedFlags flags)
    {
        if (flags == 0) return;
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
        if ((flags & ChangedFlags.Frame) != 0) RequestFrame();
        else if (tick is not null && State.RenderHold) CancelFrame();
        if ((flags & ChangedFlags.State) != 0) StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Detach()
    {
        lock (gate)
        {
            // Keep early writers waiting for the factory outcome. A failed open
            // stays failed even when disposal wins the race to reacquire gate.
            if (source == Source.Opening) source = Source.OpeningDetached;
            if (source == Source.Attached) source = Source.Detached;
            sink = null;
            Monitor.PulseAll(gate);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Detach();
            surface.Dispose();
        }
        ReleasePresentation();
    }
}
