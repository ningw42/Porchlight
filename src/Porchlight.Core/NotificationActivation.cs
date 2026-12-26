using Porchlight.Multiplexer;

namespace Porchlight.Core;

internal abstract record NotificationActivation
{
    private protected NotificationActivation() { }
    protected NotificationActivation(NotificationActivation original)
    {
        if (original?.GetType() != GetType()) throw new ArgumentException("Expected the same activation.", nameof(original));
    }

    public abstract bool FromBackground { get; }

    public sealed record Navigate(TerminalSessionId SessionId, bool FromBackground) : NotificationActivation
    {
        public TerminalSessionId SessionId { get; } = SessionId != default ? SessionId : throw new ArgumentException(nameof(SessionId));
        public override bool FromBackground { get; } = FromBackground;
    }

    public sealed record Unavailable(bool FromBackground) : NotificationActivation
    {
        public override bool FromBackground { get; } = FromBackground;
    }
}
