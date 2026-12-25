namespace Porchlight.Multiplexer;

public abstract record ReconnectResult
{
    private protected ReconnectResult() { }

    // Records also expose a protected copy constructor. Keep it for 'with',
    // but don't let another assembly use it to construct a fourth outcome.
    protected ReconnectResult(ReconnectResult original)
    {
        if (original?.GetType() != GetType()) throw new ArgumentException("Expected the same reconnect outcome.", nameof(original));
    }

    // The attempt was accepted. Only snapshots say whether the machine is connected.
    public sealed record Accepted : ReconnectResult;

    public sealed record Failed : ReconnectResult
    {
        public string Message { get; }

        public Failed(string message)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(message);
            Message = message;
        }
    }

    public sealed record Disconnected : ReconnectResult;
}
