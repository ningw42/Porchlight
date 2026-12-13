using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class PaneClipboardWritesTests
{
    sealed class UiQueue : Queue<Action>
    {
        public bool TryEnqueue(Action action) { Enqueue(action); return true; }
    }

    [TestMethod]
    public void RevokingPermissionOrFocusBeforeDeliveryDropsOnlyTheProgramWrite()
    {
        var ui = new UiQueue();
        var copied = new List<string>();
        bool allowed = true;
        var writes = new PaneClipboardWrites(ui.TryEnqueue, () => allowed, copied.Add);

        writes.PostProgramWrite("program");
        allowed = false;
        ui.Dequeue()();
        writes.WriteUserCopy("user");
        CollectionAssert.AreEqual(new[] { "user" }, copied);
    }

    [TestMethod]
    public void UserCopyWinsImmediatelyAndOnlyNewerPostsCanReplaceIt()
    {
        var ui = new UiQueue();
        var copied = new List<string>();
        var writes = new PaneClipboardWrites(ui.TryEnqueue, () => true, copied.Add);

        writes.PostProgramWrite("stale");
        writes.WriteUserCopy("user");
        CollectionAssert.AreEqual(new[] { "user" }, copied);
        ui.Dequeue()();
        CollectionAssert.AreEqual(new[] { "user" }, copied);

        writes.PostProgramWrite("also stale");
        writes.WriteUserCopy("user again");
        writes.PostProgramWrite("newer");
        ui.Dequeue()();
        Assert.AreEqual(0, ui.Count);
        CollectionAssert.AreEqual(new[] { "user", "user again", "newer" }, copied);
    }

    [TestMethod]
    public async Task ReaderCanPostWhileTheUiIsWritingToTheClipboard()
    {
        var ui = new UiQueue();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseClipboard = new ManualResetEventSlim();
        var writes = new PaneClipboardWrites(ui.TryEnqueue, () => true, _ =>
        {
            writing.SetResult();
            releaseClipboard.Wait();
        });
        writes.PostProgramWrite("first");
        var busyUi = Task.Run(ui.Dequeue());
        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() => writes.PostProgramWrite("next")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, ui.Count);
        }
        finally { releaseClipboard.Set(); await busyUi; }
    }

    [TestMethod]
    public void BurstQueuesOneUiCallbackAndCopiesOnlyTheLastText()
    {
        var ui = new UiQueue();
        var copied = new List<string>();
        var writes = new PaneClipboardWrites(ui.TryEnqueue, () => true, copied.Add);

        writes.PostProgramWrite("first");
        writes.PostProgramWrite("second");
        writes.PostProgramWrite(""); // Empty text is still a write, not an empty slot.
        Assert.AreEqual(0, copied.Count);
        ui.Dequeue()();
        Assert.AreEqual(0, ui.Count);
        CollectionAssert.AreEqual(new[] { "" }, copied);
    }
}
