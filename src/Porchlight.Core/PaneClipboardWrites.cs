namespace Porchlight.Core;

/// Coalesces program writes for one pane. User copies and queued deliveries run on the UI thread.
public sealed class PaneClipboardWrites(Func<Action, bool> tryEnqueue, Func<bool> allowProgramWrite, Action<string> write)
{
    readonly Lock gate = new();
    string? pending;
    bool queued;

    public void PostProgramWrite(string text)
    {
        lock (gate)
        {
            pending = text;
            if (queued) return;
            queued = tryEnqueue(Drain);
            if (!queued) pending = null; // Dispatcher shutdown: drop the text.
        }
    }

    public void WriteUserCopy(string text)
    {
        lock (gate) pending = null; // A queued callback must not undo an explicit copy.
        write(text);
    }

    void Drain()
    {
        string? text;
        lock (gate)
        {
            text = pending;
            pending = null;
            queued = false;
        }
        if (text != null && allowProgramWrite()) write(text);
    }
}
