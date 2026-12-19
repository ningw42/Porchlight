using System.Text;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

// Delete this UTF-16 shim and its remaining callers in #150.
public sealed partial class CoreSession
{
    public TerminalAttachment Attach(TerminalRef target, int rows, int cols, Action<char[]> consume,
        AttachmentRole role = AttachmentRole.Workspace)
    {
        var size = new TerminalSize(rows, cols);
        ArgumentNullException.ThrowIfNull(consume);
        ArgumentNullException.ThrowIfNull(target);
        lock (gate)
        {
            CheckConnected();
            if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));
            if (Occupied(target, role)) throw new CoreException("Detach the current viewer before replacing it.");
            // Legacy clients could request the auxiliary slot even for a placed terminal.
            var card = role == AttachmentRole.Auxiliary ? directory.FindBackstage(target) : null;
            var machine = RequireTerminalMachine(target, card == null ? AttachmentRole.Workspace : AttachmentRole.Auxiliary);
            return new(StartAttachment(target, size, new Utf16Output(consume), role, machine, card?.Origin.Id));
        }
    }

    sealed class Utf16Output(Action<char[]> consume) : ITerminalOutput
    {
        readonly Decoder decoder = Encoding.UTF8.GetDecoder();
        public void Write(ReadOnlySpan<byte> bytes) => Decode(bytes, false);
        public void EndOfStream() => Decode([], true);

        void Decode(ReadOnlySpan<byte> bytes, bool flush)
        {
            var chars = new char[decoder.GetCharCount(bytes, flush)];
            decoder.GetChars(bytes, chars, flush);
            if (chars.Length != 0) consume(chars);
        }
    }
}

public sealed class TerminalAttachment : IAsyncDisposable
{
    readonly ITerminalAttachment lease;
    internal TerminalAttachment(AttachmentLease lease)
    {
        this.lease = lease;
        Accepted = AwaitGrant(lease);
    }
    public bool Detaching => lease.IsEnding;
    public Task<bool> Accepted { get; }
    public Task<SessionEnd> Completion => Translate(lease.Completion);
    public ValueTask DisposeAsync() => lease.DisposeAsync();
    public void Resize(int rows, int cols) => lease.Resize(new(rows, cols));
    public void Focus(bool focused) => lease.Focus(focused);
    public void Input(ReadOnlySpan<byte> bytes, bool synchronousReply = false)
    {
        if (synchronousReply) lease.SendAutomaticReply(bytes);
        else lease.SendInput(bytes);
    }

    static async Task<bool> AwaitGrant(AttachmentLease lease)
    {
        await lease.Ready.ConfigureAwait(false);
        return lease.Accepted;
    }

    static async Task<SessionEnd> Translate(Task<AttachmentEnd> completion)
    {
        var end = await completion.ConfigureAwait(false);
        return end.Kind switch {
            AttachmentEndKind.Detached => SessionEnd.LocalDetach,
            AttachmentEndKind.Unavailable => new(EndKind.Detached, end.Message!),
            AttachmentEndKind.Exited => new(EndKind.Exited, end.Message!),
            _ => new(EndKind.Disconnected, end.Message!)
        };
    }
}
