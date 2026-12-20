namespace Porchlight.Multiplexer;

public abstract record CloseResult
{
    private protected CloseResult() { }

    // Records also expose a protected copy constructor. Keep it for 'with',
    // but don't let another assembly use it to construct a fourth outcome.
    protected CloseResult(CloseResult original)
    {
        if (original?.GetType() != GetType()) throw new ArgumentException("Expected the same close outcome.", nameof(original));
    }

    // Confirmation of intent only; the tab and its attachments may still be live.
    public sealed record Accepted : CloseResult;

    public sealed record Failed : CloseResult
    {
        public string Message { get; }

        public Failed(string message)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(message);
            Message = message;
        }
    }

    public sealed record Disconnected : CloseResult;
}
