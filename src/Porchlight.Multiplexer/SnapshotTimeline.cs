using System.Diagnostics.CodeAnalysis;

namespace Porchlight.Multiplexer;

// One serialized publisher, any number of independent readers. Only lagging
// cursors retain old revisions; the timeline keeps no reader list or history.
public sealed class SnapshotTimeline(MultiplexerSnapshot initial)
{
    internal sealed class Node(MultiplexerSnapshot snapshot)
    {
        public MultiplexerSnapshot Snapshot { get; } = snapshot;
        public volatile Node? Next;
    }

    volatile Node head = new(initial);

    public MultiplexerSnapshot Current => head.Snapshot;
    public SnapshotCursor OpenCursor() => new(head);

    public void Publish(MultiplexerSnapshot next)
    {
        var previous = head;
        if (previous.Snapshot.Connection == ConnectionState.Ended || next.Revision <= previous.Snapshot.Revision)
            throw new InvalidOperationException("Snapshots must advance strictly and stop at Ended.");

        if (previous.Snapshot.Connection == ConnectionState.Connected && next.Connection == ConnectionState.Connecting)
            throw new InvalidOperationException("A live connection cannot return to startup.");

        if (next.Connection == ConnectionState.Connected && !next.Follows(previous.Snapshot))
            throw new InvalidOperationException("Live snapshots must continue the current chain via Next.");

        // Any reader observing Current must already be able to walk to it.
        var node = new Node(next);
        previous.Next = node;
        head = node;
    }
}

// Advance on one consumer thread only.
public sealed class SnapshotCursor
{
    SnapshotTimeline.Node current;

    internal SnapshotCursor(SnapshotTimeline.Node initial) => current = initial;

    public MultiplexerSnapshot Current => current.Snapshot;

    public bool TryAdvance([NotNullWhen(true)] out MultiplexerSnapshot? next)
    {
        var following = current.Next;
        if (following == null)
        {
            next = null;
            return false;
        }
        current = following;
        next = current.Snapshot;
        return true;
    }
}
