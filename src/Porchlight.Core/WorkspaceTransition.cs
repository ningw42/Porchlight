using Porchlight.Multiplexer;

namespace Porchlight.Core;

public abstract record ViewerTransition
{
    private protected ViewerTransition() { }
    public sealed record Keep : ViewerTransition;
    public sealed record Clear : ViewerTransition;
    public sealed record Select(TerminalSessionId Pane, bool Renew = false, MachineId? ExpandMachine = null) : ViewerTransition
    {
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
    public sealed record Show(string Message) : NoticeTransition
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
    public ViewerTransition Viewer { get; }
    public NoticeTransition Notice { get; }
    public TerminalSessionId? Card { get; }

    public WorkspaceTransition(ViewerTransition viewer, NoticeTransition notice, TerminalSessionId? card = null)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        ArgumentNullException.ThrowIfNull(notice);
        if (card == default(TerminalSessionId) || card != null && viewer is ViewerTransition.Keep)
            throw new ArgumentException("A card requires a session and a workspace destination.", nameof(card));
        Viewer = viewer;
        Notice = notice;
        Card = card;
    }

    public static WorkspaceTransition Keep() => new(new ViewerTransition.Keep(), new NoticeTransition.Keep());
    public static WorkspaceTransition Clear() => new(new ViewerTransition.Clear(), new NoticeTransition.Clear());
    public static WorkspaceTransition Select(TerminalSessionId pane, bool renew = false, MachineId? expandMachine = null) =>
        new(new ViewerTransition.Select(pane, renew, expandMachine), new NoticeTransition.Clear());
}
