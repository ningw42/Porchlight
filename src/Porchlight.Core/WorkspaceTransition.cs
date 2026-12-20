using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum HandoffFocus { None, FromPane, FromClose, FromSelection }
public enum NoticeScope { Sidebar, Workspace }

public readonly record struct ViewerToken
{
    readonly long value;
    internal ViewerToken(long value) => this.value = value;
}

public abstract record ViewerTransition
{
    private protected ViewerTransition() { }
    public sealed record Keep : ViewerTransition;
    public sealed record Clear : ViewerTransition;
    public sealed record Release : ViewerTransition;
    public sealed record Select(TerminalSessionId Pane, ViewerToken Token, HandoffFocus Focus = HandoffFocus.FromSelection,
        bool Renew = false, MachineId? ExpandMachine = null) : ViewerTransition
    {
        public ViewerToken Token { get; } = Token != default ? Token : throw new ArgumentException(nameof(Token));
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

public sealed record WorkspaceTransition
{
    public MultiplexerSnapshot Snapshot { get; }
    public ViewerTransition Viewer { get; }
    public NoticeTransition Notice { get; }
    public TerminalSessionId? Card { get; }

    public WorkspaceTransition(MultiplexerSnapshot snapshot, ViewerTransition viewer, NoticeTransition notice, TerminalSessionId? card = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Snapshot = snapshot;
        ArgumentNullException.ThrowIfNull(viewer);
        ArgumentNullException.ThrowIfNull(notice);
        if (card == default(TerminalSessionId) || card != null && viewer is ViewerTransition.Keep or ViewerTransition.Release)
            throw new ArgumentException("A card requires a session and a workspace destination.", nameof(card));
        Viewer = viewer;
        Notice = notice;
        Card = card;
    }
}
