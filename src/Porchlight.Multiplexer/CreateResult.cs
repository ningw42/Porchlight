namespace Porchlight.Multiplexer;

public abstract record CreateResult
{
    private protected CreateResult() { }

    protected CreateResult(CreateResult original)
    {
        if (original?.GetType() != GetType()) throw new ArgumentException("Expected the same create outcome.", nameof(original));
    }

    public sealed record Created(SpaceId SpaceId, TabId TabId) : CreateResult
    {
        public SpaceId SpaceId { get; } = SpaceId != default ? SpaceId : throw new ArgumentException(nameof(SpaceId));
        public TabId TabId { get; } = TabId != default ? TabId : throw new ArgumentException(nameof(TabId));
    }

    public sealed record Failed : CreateResult
    {
        public string Message { get; }

        public Failed(string message)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(message);
            Message = message;
        }
    }

    public sealed record Disconnected : CreateResult;
}
