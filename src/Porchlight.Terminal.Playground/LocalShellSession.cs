using System.Threading.Channels;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal enum LocalShellExitKind { Exited, Stopped, Faulted }
internal sealed record LocalShellExit(LocalShellExitKind Kind, int? ExitCode = null, Exception? Error = null)
{
    public bool ReapFailed => Error is ShellReapException;
}

internal readonly record struct LocalShellTelemetry(long KeyboardBytes, long PasteBytes, long PointerBytes,
    long ReplyBytes, long FocusBytes, int ResizeCount, TerminalGridSize LastGridSize, int LastReplyBytes);

internal sealed class LocalShellSession : ITerminalByteSink, IAsyncDisposable
{
    private const int MaxOutstanding = 2 * 1024 * 1024;
    private readonly object gate = new();
    private readonly Channel<byte[]> input = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4096)
    {
        SingleReader = true, AllowSynchronousContinuations = false
    });
    private readonly CancellationTokenSource cancelWrites;
    private readonly ITerminalViewBinding binding;
    private LocalShellTelemetry telemetry;
    private int outstanding;
    private readonly CancellationTokenSource stop = new();
    private readonly AutoResetEvent resize = new(false);
    private TerminalGridSize requested;
    private bool draining, finished;
    private Exception? failure;
    private bool Stopping => stop.IsCancellationRequested;
    internal LocalShellTelemetry Telemetry { get { lock (gate) return telemetry; } }
    public TerminalInputMode InputMode { get; }
    internal Task<LocalShellExit> Completion { get; }

    internal LocalShellSession(TerminalGridSize initialGrid, ITerminalViewBinding binding, Func<string> commandLine,
        TerminalInputMode inputMode, Func<IPseudoConsole>? factory = null)
    {
        this.binding = binding;
        InputMode = inputMode;
        // Stop can arrive while the lifecycle worker is inside Resize. Natural
        // exit cancels only stdin so the reader can still forward the trailer.
        cancelWrites = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        telemetry = new() { LastGridSize = initialGrid };
        Completion = Task.Factory.StartNew(() => RunAsync(initialGrid, commandLine, factory ?? (() => new Win32PseudoConsole())),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    private async Task<LocalShellExit> RunAsync(TerminalGridSize grid, Func<string> command, Func<IPseudoConsole> factory)
    {
        int? exitCode = null;
        try
        {
            using var console = factory();
            stop.Token.ThrowIfCancellationRequested();
            var commandLine = command();
            stop.Token.ThrowIfCancellationRequested();
            console.Start(grid, commandLine);
            var reader = Task.Run(() => ReadAsync(console));
            var writer = Task.Run(() => WriteAsync(console));
            try
            {
                WaitForExit(console);
                lock (gate) draining = true;
                if (!Stopping) exitCode = console.ExitCode;
            }
            catch (Exception error) { Stop(error); }

            cancelWrites.Cancel();
            await Task.WhenAll(CloseAsync(console, reader), writer);
        }
        catch (OperationCanceledException) when (Stopping) { }
        catch (Exception error) { Stop(error); }
        finally
        {
            lock (gate) finished = draining = true;
            while (input.Reader.TryRead(out _)) { }
            cancelWrites.Dispose();
            resize.Dispose();
            stop.Dispose();
        }

        if (!Stopping)
        {
            try
            {
                binding.Complete();
                return new(LocalShellExitKind.Exited, exitCode);
            }
            catch (Exception error) { failure = error; }
        }
        Detach();
        return new(failure is null ? LocalShellExitKind.Stopped : LocalShellExitKind.Faulted, Error: failure);
    }

    private void WaitForExit(IPseudoConsole console)
    {
        WaitHandle[] signals = [stop.Token.WaitHandle, console.Exited, resize];
        while (WaitHandle.WaitAny(signals) == 2)
        {
            TerminalGridSize next;
            lock (gate) next = requested;
            if (next == Telemetry.LastGridSize) continue;
            console.Resize(next);
            lock (gate) telemetry = telemetry with { ResizeCount = telemetry.ResizeCount + 1, LastGridSize = next };
        }
    }

    private async Task CloseAsync(IPseudoConsole console, Task reader)
    {
        // Close can itself wait for stdout. Keep reading and let the lifecycle
        // worker reap descendants even when they hold the console open.
        bool forced = Stopping;
        if (forced) Terminate();
        var drain = Task.WhenAll(Task.Run(console.Close), reader);
        if (!forced)
        {
            try { await drain.WaitAsync(TimeSpan.FromSeconds(1), stop.Token); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { Terminate(); }
        }
        await drain;

        void Terminate()
        {
            try { console.TerminateTree(); }
            catch (Exception error) { Stop(error); }
        }
    }

    public void OnGridResized(TerminalGridSize size)
    {
        lock (gate)
        {
            if (Stopping || draining) return;
            requested = size;
            resize.Set();
        }
    }

    private int detached;
    private void Detach()
    {
        if (Interlocked.Exchange(ref detached, 1) != 0) return;
        try { binding.Dispose(); }
        catch (Exception error) { failure ??= error; }
    }

    private void Stop(Exception? error)
    {
        lock (gate)
        {
            if (finished) return;
            // A stream fault must not mask failure to reap the job on disposal.
            if (failure is null || error is ShellReapException) failure = error;
            if (Stopping) return;
            stop.Cancel();
        }
    }

    public ValueTask DisposeAsync()
    {
        Stop(null);
        if (Stopping) Detach();
        return new(Completion);
    }

    private async Task ReadAsync(IPseudoConsole console)
    {
        var buffer = new byte[16384];
        try
        {
            int count;
            while ((count = await console.ReadAsync(buffer)) > 0)
            {
                if (Stopping) continue;
                try { binding.Write(buffer.AsSpan(0, count)); }
                catch (Exception error) { Stop(error); } // Still drain through Close.
            }
        }
        catch (Exception error)
        {
            Stop(error);
            console.AbortOutput();
        }
    }

    private enum Traffic { Keyboard, Paste, Pointer, Reply, Focus }

    public void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind)
        => Enqueue(bytes, kind switch
        {
            TerminalUserInputKind.Keyboard => Traffic.Keyboard,
            TerminalUserInputKind.Paste => Traffic.Paste,
            TerminalUserInputKind.Pointer => Traffic.Pointer,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        });
    public void SendProtocolReply(ReadOnlySpan<byte> bytes) => Enqueue(bytes, Traffic.Reply);
    public void OnFocusChanged(bool focused, ReadOnlySpan<byte> report) => Enqueue(report, Traffic.Focus);

    private void Enqueue(ReadOnlySpan<byte> bytes, Traffic kind)
    {
        lock (gate)
        {
            if (Stopping || draining || bytes.IsEmpty) return;
            if (bytes.Length > MaxOutstanding - outstanding || !input.Writer.TryWrite(bytes.ToArray()))
            {
                var error = new IOException("Shell input queue full.");
                Stop(error);
                if (kind == Traffic.Reply) throw error; // Retire the stream; never re-enter the binding from a reply.
                return;
            }
            outstanding += bytes.Length;
            telemetry = kind switch
            {
                Traffic.Keyboard => telemetry with { KeyboardBytes = telemetry.KeyboardBytes + bytes.Length },
                Traffic.Focus => telemetry with { FocusBytes = telemetry.FocusBytes + bytes.Length },
                Traffic.Paste => telemetry with { PasteBytes = telemetry.PasteBytes + bytes.Length },
                Traffic.Pointer => telemetry with { PointerBytes = telemetry.PointerBytes + bytes.Length },
                Traffic.Reply => telemetry with { ReplyBytes = telemetry.ReplyBytes + bytes.Length, LastReplyBytes = bytes.Length },
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }
    }

    private async Task WriteAsync(IPseudoConsole console)
    {
        var token = cancelWrites.Token;
        try
        {
            await foreach (var data in input.Reader.ReadAllAsync(token))
            {
                int offset = 0;
                while (offset < data.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int written = await console.WriteAsync(data.AsMemory(offset), token);
                    if (written <= 0) throw new IOException("Shell stdin closed.");
                    offset += written;
                }
                lock (gate) outstanding -= data.Length;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        // Overlapped writes can report a broken pipe rather than cancellation
        // when the child closes stdin. That must not discard the stdout trailer.
        catch (IOException) when (token.IsCancellationRequested || console.Exited.WaitOne(0)) { }
        catch (Exception error) { Stop(error); }
    }
}
