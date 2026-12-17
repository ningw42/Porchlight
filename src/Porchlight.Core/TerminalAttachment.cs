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
    Action<char[]>? consume;

    internal TerminalAttachment(CoreSession session, object gate, int requestId, TerminalRef target, string requestAddress, Action<char[]> consume, AttachmentRole role)
    {
        this.session = session; this.gate = gate;
        RequestId = requestId; Target = target; RequestAddress = requestAddress; this.consume = consume; Role = role;
    }

    // Mutated under the session gate. A timeout can retire the renderer, but its
    // request/channel stays reserved until the reader sees refusal or CLOSE.
    internal AttachmentRole Role { get; }
    internal ITimer? Deadline { get; set; }
    internal SessionEnd? EarlyEnd { get; set; }
    internal int RequestId { get; }
    internal TerminalRef Target { get; }
    internal string RequestAddress { get; }
    internal uint Channel { get; private set; }
    public bool Detaching { get => Volatile.Read(ref detaching); internal set => Volatile.Write(ref detaching, value); }
    bool detaching;
    internal Queue<Frame> Output { get; } = new();
    internal int PendingBytes { get; set; }
    internal Task? Renderer { get; set; }
    bool inCallback;
    internal SessionEnd? WireEnd { get; set; }
    // Once delivery is revoked, a queued or decoding worker still needs joining but cannot start a callback.
    internal SessionEnd? DrainedEnd => Renderer == null || (consume == null && !inCallback) ? WireEnd : null;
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

    internal void Render(byte[] bytes, bool flush)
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
        try { callback(chars); }
        finally { lock (gate) inCallback = false; }
    }

    // Under the session gate, before joining either pipe loop. A confirmed exit is
    // provisional until the worker drains its trailing DATA and decoder flush.
    internal void SealTransport(SessionEnd end)
    {
        Detaching = true;
        Writes.Clear();
        WireEnd ??= end;
        if (end.Kind != EndKind.Disconnected) return;
        if (WireEnd.Kind == EndKind.Exited) WireEnd = end;
        consume = null; // Revoke callback admission even for a frame already being decoded.
        Output.Clear();
    }

    internal SessionEnd Closed(byte[] bytes)
    {
        // The reader has sealed Writes under the same gate used by TakeWrite. A
        // merely queued CLOSE (e.g. behind blocked input) cannot have been acknowledged.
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

    internal void Finish(SessionEnd end)
    {
        consume = null;
        accepted.TrySetResult(false);
        // A late CLOSE or gateway shutdown releases the slot, not the earlier retirement result.
        ended.TrySetResult(EarlyEnd ?? end);
    }
}
