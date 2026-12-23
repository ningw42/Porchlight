namespace Porchlight.Multiplexer;

public enum AttentionKind { NeedsInput, Done }

public sealed record AgentAttention(TerminalSessionId SessionId, AttentionKind Kind, InputRequest? RequestedInput,
    ProgramIdentity Program, string MachineName, string SpaceName, string Title)
{
    public TerminalSessionId SessionId { get; } = SessionId != default ? SessionId : throw new ArgumentException(nameof(SessionId));
    public AttentionKind Kind { get; } = Enum.IsDefined(Kind) ? Kind : throw new ArgumentOutOfRangeException(nameof(Kind));
    public InputRequest? RequestedInput { get; } = RequestedInput switch {
        null => null,
        { } request when Kind == AttentionKind.NeedsInput && Enum.IsDefined(request) => request,
        _ => throw new ArgumentException(nameof(RequestedInput))
    };
    public ProgramIdentity Program { get; } = Program ?? throw new ArgumentNullException(nameof(Program));
    public string MachineName { get; } = MachineName ?? throw new ArgumentNullException(nameof(MachineName));
    public string SpaceName { get; } = SpaceName ?? throw new ArgumentNullException(nameof(SpaceName));
    public string Title { get; } = Title ?? throw new ArgumentNullException(nameof(Title));
}

public abstract record AttentionChange
{
    private protected AttentionChange() { }

    // As with CloseResult, don't let a derived record use the copy constructor to add a case.
    protected AttentionChange(AttentionChange original)
    {
        if (original?.GetType() != GetType()) throw new ArgumentException("Expected the same attention change.", nameof(original));
    }

    public abstract TerminalSessionId SessionId { get; }

    public sealed record Raised(AgentAttention Attention) : AttentionChange
    {
        public AgentAttention Attention { get; } = Attention ?? throw new ArgumentNullException(nameof(Attention));
        public override TerminalSessionId SessionId => Attention.SessionId;
    }

    public sealed record Retracted(TerminalSessionId SessionId) : AttentionChange
    {
        public override TerminalSessionId SessionId { get; } = SessionId != default
            ? SessionId : throw new ArgumentException(nameof(SessionId));
    }
}
