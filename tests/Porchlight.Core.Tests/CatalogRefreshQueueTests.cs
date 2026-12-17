using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class CatalogRefreshQueueTests
{
    readonly ConcurrentQueue<Action> pending = new();

    bool TryEnqueue(Action action) { pending.Enqueue(action); return true; }

    [TestMethod]
    public void BurstQueuesOneImmediateRefreshOfTheLatestState()
    {
        int revision = 1, shown = 0;
        var refreshes = new CatalogRefreshQueue(TryEnqueue, () => shown = revision);
        refreshes.Post();
        Assert.HasCount(1, pending);

        for (int i = 2; i <= 1500; i++)
        {
            revision = i;
            refreshes.Post();
        }
        Assert.AreEqual(0, shown);
        pending.Single()();
        Assert.AreEqual(1500, shown);
    }

    [TestMethod]
    public void RejectedAndInlineEnqueuesBothLeaveTheNextPostFreeToRefresh()
    {
        int attempts = 0, shown = 0;
        var refreshes = new CatalogRefreshQueue(drain =>
        {
            if (++attempts == 1) return false;
            drain();
            return true;
        }, () => shown++);

        refreshes.Post();
        Assert.AreEqual(0, shown);
        refreshes.Post();
        Assert.AreEqual(1, shown);
        refreshes.Post();
        Assert.AreEqual(2, shown);
    }

    [TestMethod]
    public async Task ConcurrentPostsAfterTheSnapshotQueueOneFollowUpWhileRefreshIsRunning()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var shown = new List<int>();
        int revision = 0;
        var refreshes = new CatalogRefreshQueue(TryEnqueue, () =>
        {
            shown.Add(Volatile.Read(ref revision));
            if (shown.Count != 1) return;
            started.SetResult();
            resume.Wait();
        });
        refreshes.Post();
        Assert.IsTrue(pending.TryDequeue(out var first));
        var running = Task.Run(first);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var producers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                Interlocked.Increment(ref revision);
                refreshes.Post();
            }));
            await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.HasCount(1, pending);
        }
        finally { resume.Set(); await running; }

        var followUp = pending.Single();
        Assert.AreSame(first, followUp);
        followUp();
        CollectionAssert.AreEqual(new[] { 0, 8 }, shown);
    }
}
