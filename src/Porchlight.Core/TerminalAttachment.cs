using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Porchlight.Core;

public enum AttachmentRole { Workspace, Auxiliary }

/// One viewer lease. Keeping an old lease (for example, in a late UI callback) never
/// grants access to the session's next terminal, even if the core reuses a channel.
public sealed class TerminalAttachment : IAsyncDisposable
{
    readonly CoreSession session;
    readonly object gate; // Shared with the session so callback admission and transport loss are atomic.
    readonly TaskCompletionSource<bool> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<SessionEnd> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    readonly Queue<Frame> output = new();
    int pendingBytes;
    Task? worker;
    Action<char[]>? consume;
    bool inCallback;
    SessionEnd? wireEnd;
    volatile bool detaching;

    internal TerminalAttachment(CoreSession session, object gate, int requestId, TerminalRef target, string requestAddress, Action<char[]> consume, AttachmentRole role)
    {
        this.session = session; this.gate = gate;
        RequestId = requestId; Target = target; RequestAddress = requestAddress; this.consume = consume; Role = role;
    }

    // Mutated under the session gate. A timeout can retire the renderer, but its
    // request/channel stays reserved until the reader sees refusal or CLOSE.
    internal AttachmentRole Role { get; }
    internal ITimer? Deadline { get; set; }
    internal SessionEnd? Retirement { get; private set; }
    internal bool WireClosed => wireEnd != null;
    internal bool NeedsPipe => !WireClosed && Retirement == null;
    internal int RequestId { get; }
    internal TerminalRef Target { get; }
    internal string RequestAddress { get; }
    internal uint Channel { get; private set; }
    public bool Detaching => detaching;
    bool closeIssued;
    internal CoreSession.Outbox Writes { get; } = new();
    bool automaticInput;

    /// True only for a validated attach grant, even if DisposeAsync is already waiting to detach it.
    public Task<bool> Accepted => accepted.Task;
    /// No render callback is running or will run for this lease after Completion.
    public Task<SessionEnd> Completion => ended.Task;

    public void Input(ReadOnlySpan<byte> bytes, bool synchronousReply = false)
    {
        if (!bytes.IsEmpty) session.Send(this, synchronousReply ? Kind.AutomaticInput : Kind.Data, bytes);
    }

    internal static void CheckSize(int rows, int cols)
    {
        if (rows is < 1 or > ushort.MaxValue || cols is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(rows));
    }

    public void Resize(int rows, int cols)
    {
        CheckSize(rows, cols);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(size, (ushort)cols);
        BinaryPrimitives.WriteUInt16LittleEndian(size[2..], (ushort)rows);
        session.Send(this, Kind.Resize, size);
    }

    public void Focus(bool focused) => session.Send(this, Kind.Focus, [focused ? (byte)1 : (byte)0]);
    public ValueTask DisposeAsync() => session.Detach(this);

    internal void Grant(uint channel, bool available, bool automaticInput)
    {
        Channel = channel; this.automaticInput = automaticInput;
        accepted.TrySetResult(available); // A retired grant is only for CLOSE.
    }

    internal Frame TakeWrite()
    {
        var f = Writes.Take();
        if (f.Kind == Kind.Close) closeIssued = true;
        return new(Channel, f.Kind == Kind.AutomaticInput && !automaticInput ? Kind.Data : f.Kind, f.Bytes);
    }

    // The credit window includes the frame in flight. Only one worker at a time
    // touches the streaming decoder, even when the queue empties between frames.
    internal void ReceiveData(Frame frame)
    {
        if (Detaching || frame.Bytes.Length == 0) return;
        if (frame.Bytes.Length > Wire.Window - pendingBytes) throw new InvalidDataException("Exceeded terminal credit.");
        pendingBytes += frame.Bytes.Length;
        Enqueue(frame);
    }

    void Enqueue(Frame frame)
    {
        output.Enqueue(frame);
        worker ??= Task.Run(Drain);
    }

    void Drain()
    {
        while (true)
        {
            Frame frame;
            lock (gate)
            {
                if (!output.TryDequeue(out frame))
                {
                    worker = null;
                    CompleteIfIdle();
                    return;
                }
            }
            bool delivered;
            try { Render(frame.Bytes, frame.Kind == Kind.Close); delivered = true; }
            catch (Exception) { delivered = false; }
            lock (gate)
            {
                inCallback = false;
                if (consume == null) continue; // Revoked while decoding or inside the callback.
                if (!delivered)
                {
                    RenderFailed();
                    continue;
                }
                pendingBytes -= frame.Bytes.Length;
                if (!Detaching) session.Credit(this, frame);
            }
        }
    }

    void Render(byte[] bytes, bool flush)
    {
        var chars = new char[decoder.GetCharCount(bytes, flush)];
        decoder.GetChars(bytes, chars, flush);
        if (chars.Length == 0) return;

        // Neither decoding nor native output holds the session gate.
        Action<char[]> callback;
        lock (gate)
        {
            if (consume == null) return;
            callback = consume;
            inCallback = true;
        }
        callback(chars);
    }

    void RenderFailed()
    {
        var failure = new SessionEnd(EndKind.Disconnected, "Could not render terminal output. Reselect it to reconnect.");
        if (!Detaching && !session.Stopping)
        {
            session.BeginDetach(this);
            Retire(failure);
        }
        else InterruptDrain(failure);
    }

    void InterruptDrain(SessionEnd failure)
    {
        // Even during graceful shutdown, an exit is provisional until delivery succeeds.
        if (wireEnd?.Kind == EndKind.Exited) wireEnd = failure;
        RevokeOutput();
    }

    internal bool TryBeginDetach()
    {
        if (Detaching) return false; // Don't interrupt an exit drain.
        RevokeOutput();
        return true;
    }

    void RevokeOutput()
    {
        detaching = true;
        consume = null;
        output.Clear();
        pendingBytes = 0;
    }

    internal void Retire(SessionEnd end)
    {
        Retirement ??= end;
        if (consume != null) RevokeOutput();
        if (worker == null) CompleteIfIdle();
    }

    internal void EndWire(SessionEnd end)
    {
        wireEnd = end;
        Writes.Clear();
        if (!Detaching && end.Kind == EndKind.Exited) Enqueue(new(Channel, Kind.Close, []));
        detaching = true;
        if (worker == null) CompleteIfIdle();
    }

    // Seal under the session gate before joining the pipe loops. Graceful shutdown
    // preserves a pending exit drain; transport loss revokes even a decoding frame.
    internal Task? SealTransport(SessionEnd end)
    {
        detaching = true;
        Writes.Clear();
        wireEnd ??= end;
        if (end.Kind == EndKind.Disconnected) InterruptDrain(end);
        return worker;
    }

    internal SessionEnd ParseClose(byte[] bytes)
    {
        // TakeWrite shares this gate. A CLOSE still queued behind blocked input
        // cannot have been acknowledged.
        if (bytes.Length == 0)
        {
            if (!closeIssued) throw new InvalidDataException("Unsolicited close.");
            return SessionEnd.LocalDetach;
        }
        var msg = Wire.Parse(bytes);
        var reason = msg.GetProperty("reason").GetString();
        if (reason is "holder_lost" or "host_shutdown" or "server_stop" or "stopped_by_restart" or "signaled")
            return new(EndKind.Disconnected, "Terminal stream lost; no program exit confirmed.");
        if (reason is not ("exited" or "killed")) throw new InvalidDataException("Invalid close reason.");
        string code = msg.TryGetProperty("exit_code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? $" (code {n})" : "";
        return new(EndKind.Exited, "Program " + reason + code + ".");
    }

    internal void CompleteIfIdle()
    {
        // On transport loss a revoked decoder cannot start a callback. Its worker
        // still belongs to the session teardown barrier, not to the idle viewer.
        if (worker != null && (consume != null || inCallback)) return;
        if (wireEnd != null && worker == null) session.Release(this);
        if ((Retirement ?? wireEnd) is not { } end) return;
        consume = null;
        accepted.TrySetResult(false);
        ended.TrySetResult(end);
    }
}
