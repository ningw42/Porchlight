using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Porchlight.Multiplexer;

namespace Porchlight.App;

// One worker per attachment: rendering can synchronously enqueue a reply, even during repaint.
internal sealed class ScriptedAttachment : ITerminalAttachment
{
    readonly Channel<Action> commands = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ITerminalOutput output;
    volatile AttachmentEnd? end;
    AttachmentEnd? expectedFailure;
    internal readonly ConcurrentQueue<TerminalSize> Sizes = new();
    internal readonly ConcurrentQueue<bool> FocusChanges = new();
    internal volatile int Inputs, Replies;

    internal TerminalDisplay? InitialDisplay { get; }
    internal readonly ConcurrentQueue<TerminalDisplay> Updates = new();
    internal bool HasDisplay(int updates, TerminalDisplay display) =>
        Updates.Count == updates && (updates == 0 ? InitialDisplay : Updates.Last()) == display;

    public ScriptedAttachment(TerminalSessionId id, ITerminalOutput output, AttachmentEnd? rejection, TerminalDisplay? display = null)
    {
        InitialDisplay = display;
        this.output = output;
        expectedFailure = rejection;
        if (rejection != null) End(rejection);
        else commands.Writer.TryWrite(() => output.Write(Encoding.UTF8.GetBytes($"VT {id.Value}\r\n\e[5n")));
        Completion = Task.Run(Run);
    }

    internal bool EndedAsExpected => Completion.IsCompletedSuccessfully && (expectedFailure != null
        ? Completion.Result == expectedFailure
        : Completion.Result.Kind is AttachmentEndKind.Detached or AttachmentEndKind.Exited);

    public bool IsEnding => end != null;
    public Task<bool> Ready => ready.Task;
    public Task<AttachmentEnd> Completion { get; }

    async Task<AttachmentEnd> Run()
    {
        lock (commands) ready.SetResult(!IsEnding);
        try
        {
            await foreach (var command in commands.Reader.ReadAllAsync())
            {
                if (end is { Kind: not AttachmentEndKind.Exited }) break;
                command();
            }
            if (end?.Kind == AttachmentEndKind.Exited) output.EndOfStream();
        }
        catch (Exception) { End(new(AttachmentEndKind.Disconnected, "Test output failed.")); }
        return end!;
    }

    internal void Exit(string message) => End(new(AttachmentEndKind.Exited, message));

    internal void LoseStream(string message)
    {
        expectedFailure = new(AttachmentEndKind.Disconnected, message);
        End(expectedFailure);
    }

    internal void End(AttachmentEnd reason)
    {
        lock (commands)
        {
            if (end != null)
            {
                if (end.Kind == AttachmentEndKind.Exited && reason.Kind == AttachmentEndKind.Disconnected) end = reason;
                return;
            }
            end = reason;
            // The incomplete scalar is visible only if the sink receives the exit flush.
            if (reason.Kind == AttachmentEndKind.Exited) commands.Writer.TryWrite(() => output.Write([.. "Final: "u8, 0xe2]));
            commands.Writer.TryComplete();
        }
    }

    public ValueTask DisposeAsync()
    {
        End(new(AttachmentEndKind.Detached, null));
        return new(Completion);
    }

    void Enqueue(Action command)
    {
        lock (commands) commands.Writer.TryWrite(command);
    }

    public void SendInput(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        var copy = bytes.ToArray();
        Enqueue(() =>
        {
            Inputs++;
            output.Write(copy);
            if (copy.AsSpan().SequenceEqual("\r"u8)) output.Write(Encoding.UTF8.GetBytes($"\nEnter {Inputs}\r\n"));
        });
    }

    public void SendAutomaticReply(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        bool statusOk = bytes.SequenceEqual("\e[0n"u8);
        Enqueue(() =>
        {
            Replies++;
            if (statusOk) output.Write("DSR ok\r\n"u8);
        });
    }

    public void Resize(TerminalSize size)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(size, default);
        // Record admission, not worker delivery: a checkpoint following a UI edit
        // must see every size and display command issued by that edit.
        lock (commands) if (!IsEnding) Sizes.Enqueue(size);
    }

    public void UpdateDisplay(TerminalDisplay display)
    {
        ArgumentNullException.ThrowIfNull(display);
        lock (commands) if (!IsEnding) Updates.Enqueue(display);
    }

    public void Focus(bool focused) => Enqueue(() => FocusChanges.Enqueue(focused));
}
