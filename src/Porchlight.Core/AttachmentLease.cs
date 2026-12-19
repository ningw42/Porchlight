using System.Buffers.Binary;
using System.Text.Json;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum AttachmentRole { Workspace, Auxiliary }

/// One viewer lease. Keeping an old lease (for example, in a late UI callback) never
/// grants access to the session's next terminal, even if the core reuses a channel.
internal sealed class AttachmentLease(CoreSession session, object gate, int requestId, TerminalRef target,
    string requestAddress, ITerminalOutput output, AttachmentRole role, string? originId) : ITerminalAttachment
{
    readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<AttachmentEnd> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Queue<Frame> frames = new();
    int pendingBytes;
    Task? worker;
    ITerminalOutput? sink = output;
    AttachmentEnd? wireEnd;
    AttachmentEnd detachEnd = new(AttachmentEndKind.Detached, null);
    volatile bool ending;

    // Mutated under the session gate. A timeout can retire the renderer, but its
    // request/channel stays reserved until the reader sees refusal or CLOSE.
    internal AttachmentRole Role { get; } = role;
    internal string? OriginId { get; set; } = originId;
    internal ITimer? Deadline { get; set; }
    internal AttachmentEnd? Retirement { get; private set; }
    internal bool WireClosed => wireEnd != null;
    bool OutputRevoked => sink == null;
    internal int RequestId { get; } = requestId;
    internal TerminalRef Target { get; } = target;
    internal string RequestAddress { get; } = requestAddress;
    internal uint Channel { get; private set; }
    public bool IsEnding => ending;
    bool closeIssued;
    internal CoreSession.Outbox Writes { get; } = new();
    bool automaticInput;

    public Task<bool> Ready => ready.Task;
    public Task<AttachmentEnd> Completion => ended.Task;

    public void SendInput(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty) session.Send(this, Kind.Data, bytes);
    }

    public void SendAutomaticReply(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty) session.Send(this, Kind.AutomaticInput, bytes);
    }

    public void Resize(TerminalSize size)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(size, default);
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)size.Columns);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[2..], (ushort)size.Rows);
        session.Send(this, Kind.Resize, bytes);
    }

    public void Focus(bool focused) => session.Send(this, Kind.Focus, [focused ? (byte)1 : (byte)0]);
    public ValueTask DisposeAsync() => session.Detach(this);

    // Accepted includes grants crossing local detach; only the #150 shim needs it.
    internal bool Accepted { get; private set; }
    internal void Grant(uint channel, bool available, bool automaticInput)
    {
        Channel = channel; this.automaticInput = automaticInput;
        if (ready.Task.IsCompleted) return; // A grant after retirement is only for CLOSE.
        Accepted = available;
        ready.SetResult(available && !IsEnding);
    }

    internal Frame TakeWrite()
    {
        var f = Writes.Take();
        if (f.Kind == Kind.Close) closeIssued = true;
        return new(Channel, f.Kind == Kind.AutomaticInput && !automaticInput ? Kind.Data : f.Kind, f.Bytes);
    }

    // The credit window includes the frame in flight.
    internal void ReceiveData(Frame frame)
    {
        if (IsEnding || frame.Bytes.Length == 0) return;
        if (frame.Bytes.Length > Wire.Window - pendingBytes) throw new InvalidDataException("Exceeded terminal credit.");
        pendingBytes += frame.Bytes.Length;
        Enqueue(frame);
    }

    void Enqueue(Frame frame)
    {
        frames.Enqueue(frame);
        worker ??= Task.Run(Drain);
    }

    void Drain()
    {
        while (true)
        {
            Frame frame;
            ITerminalOutput admittedSink;
            lock (gate)
            {
                if (!frames.TryDequeue(out frame))
                {
                    worker = null;
                    CompleteAndReleaseIfReady();
                    return;
                }
                // Revocation clears the queue under this same gate. Once admitted,
                // the callback belongs to the worker that Completion joins.
                admittedSink = sink!;
            }
            bool delivered;
            try
            {
                if (frame.Kind == Kind.Close) admittedSink.EndOfStream();
                else admittedSink.Write(frame.Bytes);
                delivered = true;
            }
            catch (Exception) { delivered = false; }
            lock (gate)
            {
                if (OutputRevoked) continue;
                if (!delivered)
                {
                    RenderFailed();
                    continue;
                }
                pendingBytes -= frame.Bytes.Length;
                session.Credit(this, frame);
            }
        }
    }

    void RenderFailed()
    {
        var failure = new AttachmentEnd(AttachmentEndKind.Disconnected, "Could not render terminal output. Reselect it to reconnect.");
        if (!session.BeginDetach(this, failure)) InterruptDrain(failure);
    }

    void InterruptDrain(AttachmentEnd failure)
    {
        // Even during graceful shutdown, an exit is provisional until delivery succeeds.
        if (wireEnd?.Kind == AttachmentEndKind.Exited) wireEnd = failure;
        RevokeOutput();
    }

    internal bool TryBeginDetach(AttachmentEnd? cause)
    {
        if (WireClosed || OutputRevoked) return false;
        // Only failures retire the renderer immediately. Otherwise an empty CLOSE
        // confirms this cause, but a crossing refusal, exit or loss speaks for itself.
        if (cause?.Kind == AttachmentEndKind.Disconnected) Retire(cause);
        else
        {
            if (cause != null) detachEnd = cause;
            RevokeOutput();
        }
        return true;
    }

    void RevokeOutput()
    {
        ending = true;
        sink = null;
        frames.Clear();
        pendingBytes = 0;
    }

    internal void Retire(AttachmentEnd end)
    {
        Retirement ??= end;
        RevokeOutput();
        CompleteAndReleaseIfReady();
    }

    internal void EndWire(AttachmentEnd end)
    {
        wireEnd = end;
        Writes.Clear();
        ending = true;
        if (end.Kind != AttachmentEndKind.Exited) RevokeOutput();
        else if (!OutputRevoked) Enqueue(new(Channel, Kind.Close, []));
        CompleteAndReleaseIfReady();
    }

    // Seal under the session gate before joining the pipe loops. Graceful shutdown
    // preserves a pending exit drain; transport loss interrupts it.
    internal Task? SealTransport(AttachmentEnd end)
    {
        ending = true;
        Writes.Clear();
        wireEnd ??= end.Kind == AttachmentEndKind.Detached ? detachEnd : end;
        if (end.Kind == AttachmentEndKind.Disconnected) InterruptDrain(end);
        return worker;
    }

    internal AttachmentEnd ParseClose(byte[] bytes)
    {
        // TakeWrite shares this gate. A CLOSE still queued behind blocked input
        // cannot have been acknowledged.
        if (bytes.Length == 0)
        {
            if (!closeIssued) throw new InvalidDataException("Unsolicited close.");
            return detachEnd;
        }
        var msg = Wire.Parse(bytes);
        var reason = msg.GetProperty("reason").GetString();
        if (reason is "holder_lost" or "host_shutdown" or "server_stop" or "stopped_by_restart" or "signaled")
            return new(AttachmentEndKind.Disconnected, "Terminal stream lost; no program exit confirmed.");
        if (reason is not ("exited" or "killed")) throw new InvalidDataException("Invalid close reason.");
        string code = msg.TryGetProperty("exit_code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? $" (code {n})" : "";
        return new(AttachmentEndKind.Exited, "Program " + reason + code + ".");
    }

    internal void CompleteAndReleaseIfReady()
    {
        if (worker != null) return;
        if (wireEnd != null) session.Release(this);
        if ((Retirement ?? wireEnd) is not { } end) return;
        sink = null;
        ready.TrySetResult(false);
        ended.TrySetResult(end);
    }
}
