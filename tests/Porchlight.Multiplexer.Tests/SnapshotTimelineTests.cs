using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class SnapshotTimelineTests
{
    [TestMethod]
    public async Task ObservingCurrentGuaranteesEveryPrecedingLinkIsAlreadyVisible()
    {
        var timeline = new SnapshotTimeline(MultiplexerSnapshot.Connecting(0));
        var cursor = timeline.OpenCursor();
        const int count = 10_000;
        var writer = Task.Run(() =>
        {
            for (int i = 1; i <= count; i++) timeline.Publish(MultiplexerSnapshot.Connecting(i));
        });
        do
        {
            var observed = timeline.Current;
            while (cursor.Current.Revision < observed.Revision)
            {
                var previous = cursor.Current;
                Assert.IsTrue(cursor.TryAdvance(out var next));
                Assert.AreEqual(previous.Revision + 1, next.Revision);
            }
            Assert.AreSame(observed, cursor.Current);
            await Task.Yield();
        } while (cursor.Current.Revision < count);
        await writer;
    }

    [TestMethod]
    public void CursorsStartAtCurrentAndKeepIndependentPositionsThroughEnded()
    {
        var initial = MultiplexerSnapshot.Connecting(1);
        var timeline = new SnapshotTimeline(initial);
        var first = timeline.OpenCursor();
        Assert.AreSame(initial, first.Current);
        Assert.IsFalse(first.TryAdvance(out var missing));
        Assert.IsNull(missing);

        var live = new MultiplexerSnapshot(4, default, [], [], [], []);
        timeline.Publish(live);
        var second = timeline.OpenCursor();
        Assert.AreSame(live, second.Current);
        Assert.Throws<InvalidOperationException>(() => timeline.Publish(live));
        Assert.Throws<InvalidOperationException>(() => timeline.Publish(initial));
        Assert.Throws<InvalidOperationException>(() => timeline.Publish(MultiplexerSnapshot.Connecting(5)));
        var ended = MultiplexerSnapshot.Ended("Done");
        timeline.Publish(ended);
        Assert.Throws<InvalidOperationException>(() => timeline.Publish(ended));
        Assert.AreSame(ended, timeline.Current);
        Assert.IsTrue(second.TryAdvance(out var last));
        Assert.AreSame(ended, last);
        Assert.AreSame(initial, first.Current);
        Assert.IsTrue(first.TryAdvance(out var next));
        Assert.AreSame(live, next);
        Assert.IsTrue(first.TryAdvance(out next));
        Assert.AreSame(ended, next);
        Assert.IsFalse(first.TryAdvance(out _));
        Assert.AreSame(ended, first.Current);
    }
}
