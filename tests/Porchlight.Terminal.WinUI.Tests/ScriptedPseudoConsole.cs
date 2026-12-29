using System.Threading.Channels;
using Porchlight.Terminal.Playground;

namespace Porchlight.Terminal.WinUI.Tests;

public enum ShellFault { None, Start, Read, Write, Surface, BrokenPipe }

internal sealed class ScriptedPseudoConsole : IPseudoConsole
{
    private readonly ManualResetEvent exited = new(false);
    private readonly Channel<byte[]> output = Channel.CreateUnbounded<byte[]>();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource WriteCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Writable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Forwarded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Channel<byte> Input { get; } = Channel.CreateUnbounded<byte>();
    private bool deliveredChunk;
    public void Output(ReadOnlySpan<byte> bytes) => output.Writer.TryWrite(bytes.ToArray());
    public WaitHandle Exited => exited;
    public int ExitCode { get; private set; }
    public bool Started { get; private set; }
    public bool Disposed { get; private set; }
    public bool Drained { get; private set; }

    public ShellFault Fault { get; init; }
    public bool FailReap { get; init; }
    public bool HoldStartup { get; init; }
    public bool HoldClose { get; init; }
    public TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource terminated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Starting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Channel<TerminalGridSize> Resizes { get; } = Channel.CreateUnbounded<TerminalGridSize>();
    public Channel<bool> AllowResize { get; } = Channel.CreateUnbounded<bool>();
    private volatile bool resizing;
    public bool ClosedDuringResize { get; private set; }
    public void Start(TerminalGridSize grid, string commandLine)
    {
        Started = true;
        if (Fault == ShellFault.Start) throw new IOException(Fault.ToString());
        if (HoldStartup) Starting.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
    }
    public void Exit(int code)
    {
        ExitCode = code;
        exited.Set();
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer)
    {
        if (Fault == ShellFault.Read) throw new IOException(Fault.ToString());
        // A second read means the first binding.Write (including replies) returned.
        if (deliveredChunk) Forwarded.TrySetResult();
        var data = await output.Reader.ReadAsync();
        deliveredChunk = true;
        data.CopyTo(buffer);
        if (data.Length == 0)
        {
            Drained = true;
            drained.TrySetResult();
        }
        return data.Length;
    }

    public void Close()
    {
        ClosedDuringResize = resizing;
        Closing.TrySetResult();
        if (HoldClose) terminated.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        output.Writer.TryWrite("trailer"u8.ToArray());
        output.Writer.TryWrite([]);
        if (!drained.Task.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("Close requires an active drain.");
    }

    public async ValueTask<int> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        Writing.TrySetResult();
        try { await Writable.Task.WaitAsync(cancellation); }
        catch (OperationCanceledException)
        {
            WriteCancelled.TrySetResult();
            if (Fault == ShellFault.BrokenPipe) throw new IOException("broken pipe");
            throw;
        }
        if (Fault == ShellFault.Write && Input.Reader.Count != 0) throw new IOException(Fault.ToString());
        Input.Writer.TryWrite(bytes.Span[0]);
        return 1;
    }

    public void Resize(TerminalGridSize grid)
    {
        resizing = true;
        Resizes.Writer.TryWrite(grid);
        AllowResize.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        resizing = false;
    }
    public bool Terminated => terminated.Task.IsCompleted;
    public void TerminateTree() => terminated.TrySetResult();
    public void AbortOutput() => drained.TrySetResult();
    public void Dispose()
    {
        exited.Dispose();
        Disposed = true;
        if (FailReap) throw new ShellReapException(new TimeoutException());
    }
}
