namespace Porchlight.Core;

/// One pane's pending clipboard text. Only the UI thread calls WriteNow or runs a posted callback.
public sealed class PaneClipboardWrites(Func<Action, bool> tryEnqueue, Func<bool> allowProgramWrite, Action<string> writeIfCurrent)
{
    readonly Lock gate = new();
    string? pending;
    bool queued;

    public void Post(string text)
    {
        lock (gate)
        {
            pending = text;
            if (queued) return;
            queued = tryEnqueue(Drain);
            if (!queued) pending = null; // Dispatcher shutdown: drop the text.
        }
    }

    public void WriteNow(string text)
    {
        lock (gate) pending = null; // A queued callback must not undo an explicit copy.
        writeIfCurrent(text);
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
        if (text != null && allowProgramWrite()) writeIfCurrent(text);
    }
}
