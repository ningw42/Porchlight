using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum HandoffFocus { None, FromPane, FromClose, FromSelection }
public enum NoticeScope { Sidebar, Pane }

public readonly record struct TerminalViewToken
{
    readonly long value;
    internal TerminalViewToken(long value) => this.value = value;
}

public abstract record TerminalViewTransition
{
    private protected TerminalViewTransition() { }
    public sealed record Keep : TerminalViewTransition;
    public sealed record Clear : TerminalViewTransition;
    public sealed record Release : TerminalViewTransition;
    public sealed record Select(TerminalSessionId Pane, TerminalViewToken Token, HandoffFocus Focus = HandoffFocus.FromSelection,
        bool Renew = false, MachineId? ExpandMachine = null) : TerminalViewTransition
    {
        public TerminalViewToken Token { get; } = Token != default ? Token : throw new ArgumentException(nameof(Token));
        public TerminalSessionId Pane { get; } = Pane != default ? Pane : throw new ArgumentException(nameof(Pane));
        public MachineId? ExpandMachine { get; } = ExpandMachine != default(MachineId) ? ExpandMachine :
            throw new ArgumentException(nameof(ExpandMachine));
    }
}

public abstract record NoticeTransition
{
    private protected NoticeTransition() { }
    public sealed record Keep : NoticeTransition;
    public sealed record Clear(string? OnlyIf = null) : NoticeTransition
    {
        public string? OnlyIf { get; } = OnlyIf == null ? null : RequireMessage(OnlyIf);
        public bool Matches(string? message) => OnlyIf == null || OnlyIf == message;
    }
    public sealed record Show(string Message, NoticeScope Scope = NoticeScope.Sidebar) : NoticeTransition
    {
        public string Message { get; } = RequireMessage(Message);
    }

    static string RequireMessage(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return message;
    }
}

public sealed record WindowTransition
{
    public MultiplexerSnapshot Snapshot { get; }
    public TerminalViewTransition TerminalView { get; }
    public NoticeTransition Notice { get; }
    public TerminalSessionId? Card { get; }

    public WindowTransition(MultiplexerSnapshot snapshot, TerminalViewTransition terminalView, NoticeTransition notice, TerminalSessionId? card = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Snapshot = snapshot;
        ArgumentNullException.ThrowIfNull(terminalView);
        ArgumentNullException.ThrowIfNull(notice);
        if (card == default(TerminalSessionId) || card != null && terminalView is TerminalViewTransition.Keep or TerminalViewTransition.Release)
            throw new ArgumentException("A Backstage card requires a session ID and a Select or Clear terminal view transition.", nameof(card));
        TerminalView = terminalView;
        Notice = notice;
        Card = card;
    }
}
