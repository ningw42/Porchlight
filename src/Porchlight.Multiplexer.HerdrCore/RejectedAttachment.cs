namespace Porchlight.Multiplexer.HerdrCore;

// No request, channel or output worker was acquired.
internal sealed class RejectedAttachment(AttachmentEnd end) : ITerminalAttachment
{
    internal static readonly RejectedAttachment Disconnected = new(new(AttachmentEndKind.Disconnected,
        "Connection closed. Reconnect and select again."));
    internal static readonly RejectedAttachment Unavailable = new(new(AttachmentEndKind.Unavailable,
        "That program or machine is no longer available. Select a live terminal on the intended machine."));
    internal static readonly RejectedAttachment Occupied = new(new(AttachmentEndKind.Unavailable,
        "Detach the current viewer before replacing it."));
    internal static readonly RejectedAttachment Offline = new(new(AttachmentEndKind.Detached, null));

    public bool IsEnding => true;
    public Task<bool> Ready => Task.FromResult(false);
    public Task<AttachmentEnd> Completion { get; } = Task.FromResult(end);
    public void SendInput(ReadOnlySpan<byte> bytes) { }
    public void SendAutomaticReply(ReadOnlySpan<byte> bytes) { }
    public void Resize(TerminalSize size) => ArgumentOutOfRangeException.ThrowIfEqual(size, default);
    public void Focus(bool focused) { }
    public void UpdateDisplay(TerminalDisplay display) => ArgumentNullException.ThrowIfNull(display);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
