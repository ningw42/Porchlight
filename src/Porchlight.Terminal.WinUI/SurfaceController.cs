namespace Porchlight.Terminal.WinUI;

internal sealed class SurfaceController : IDisposable
{
    private enum Source { Unclaimed, Direct, Opening, OpeningDetached, Attached, Detached, OpenFailed }

    private readonly Action<Action> post;
    private readonly SurfaceHandle surface;
    private readonly object gate = new();
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private TerminalGridSize reportedGrid;
    private bool reportedFocus;
    private int pending;
    private volatile bool disposed;
    private Source source;
    private bool faulted;
    private int streamThread;
    private ITerminalByteSink? sink;

    internal SurfaceController(Action<Action> post)
    {
        this.post = post;
        surface = new SurfaceHandle(Fault);
    }

    internal event EventHandler? StateChanged;
    internal event EventHandler? Faulted;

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

    internal void ResizeGrid(TerminalGridSize grid)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ThrowIfFaulted();
            if (grid == default) throw new ArgumentOutOfRangeException(nameof(grid));
            if (surface.State.GridSize == grid) return;
            Changed(surface.Resize(grid));
        }
        ReportViewState();
    }

    internal TerminalInputMode InputMode { get; set; } = TerminalInputMode.Vt;
    internal bool IsHidden { get; set { field = value; ReportViewState(); } }
    internal bool IsInputEnabled { get; set { field = value; ReportViewState(); } } = true;
    internal bool IsWindowActive { get; set { field = value; ReportViewState(); } }
    internal bool HasFocus { get; set { field = value; ReportViewState(); } }

    private void ReportViewState()
    {
        ITerminalByteSink target;
        TerminalGridSize? resize = null;
        bool focus;
        lock (gate)
        {
            if (sink is null || faulted) return;
            target = sink;
            var grid = surface.State.GridSize;
            if (!IsHidden && grid != reportedGrid) resize = reportedGrid = grid;
        }
        if (resize.HasValue) target.OnGridResized(resize.Value);
        // The host may have detached or changed focus during the resize.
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

    private void Changed(int flags)
    {
        if (flags != 0 && Interlocked.Or(ref pending, flags) == 0)
            post(() =>
            {
                Interlocked.Exchange(ref pending, 0);
                if (!disposed) StateChanged?.Invoke(this, EventArgs.Empty);
            });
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
    }
}
