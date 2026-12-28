using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class SurfaceControllerTests
{
    private readonly Queue<Action> ui = new();

    [TestMethod]
    public void ReadOnlyViewReadsThroughImmediatelyAndCoalescesNotifications()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        Assert.AreEqual(new TerminalGridSize(30, 80), surface.State.GridSize);
        int changes = 0;
        surface.StateChanged += (_, _) => changes++;
        surface.Write("\x1b[2;1H"u8);
        surface.Write("字\x1b[6n"u8);
        Assert.AreEqual("字", surface.ReadViewportRow(1));
        Assert.AreEqual(new TerminalCursor(2, 1, true, false), surface.State.Cursor);
        Assert.AreEqual(0, changes);
        ui.Dequeue()();
        Assert.AreEqual(1, changes);
        Assert.IsEmpty(ui);
        Assert.ThrowsExactly<InvalidOperationException>(() => surface.Connect((_, b) => new Sink(b)));
        surface.Reset();
        Assert.AreEqual("", surface.ReadViewportRow(1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => surface.ReadViewportRow(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalGridSize(0, 10));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalGridSize(10, 65536));
    }

    private sealed class Sink(ITerminalViewBinding binding) : ITerminalByteSink
    {
        public ITerminalViewBinding Binding => binding;
        public string Replies = "";
        public string Input = "";
        public List<TerminalGridSize> Grids = [];
        public List<bool> Focus = [];
        public Action? OnFocus, OnResize;
        public void OnGridResized(TerminalGridSize grid)
        {
            Grids.Add(grid);
            OnResize?.Invoke();
        }
        public void OnFocusChanged(bool focused)
        {
            Focus.Add(focused);
            if (focused) OnFocus?.Invoke();
        }
        public int ReplyThread;
        public Action? OnReply;

        public void SendProtocolReply(ReadOnlySpan<byte> bytes)
        {
            Replies += Encoding.UTF8.GetString(bytes);
            ReplyThread = Environment.CurrentManagedThreadId;
            OnReply?.Invoke();
        }

        public void SendUserInput(ReadOnlySpan<byte> bytes) => Input += Encoding.UTF8.GetString(bytes);
    }

    private static Task<int> StartWaitingWriter(ITerminalViewBinding binding, byte[] bytes)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                binding.WriteVt(bytes);
                done.SetResult(Environment.CurrentManagedThreadId);
            }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.Start();
        // Observe a dedicated worker blocked inside WriteVt, not just scheduled
        // to call it. The factory must not publish or fail until then.
        Assert.IsTrue(SpinWait.SpinUntil(() => done.Task.IsCompleted ||
            thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(5)));
        Assert.IsFalse(done.Task.IsCompleted);
        return done.Task;
    }

    [TestMethod]
    public async Task ConnectPublishesBeforeEarlyWorkerCanDeliverReplies()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        var grid = new TerminalGridSize(20, 40);
        surface.ResizeGrid(grid);
        Task<int>? worker = null;
        var sink = surface.Connect((state, binding) =>
        {
            Assert.AreEqual(grid, state.GridSize);
            worker = StartWaitingWriter(binding, Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 100))));
            return new Sink(binding);
        });
        var thread = await worker!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(thread, sink.ReplyThread);
        Assert.AreEqual(string.Concat(Enumerable.Repeat("\x1b[1;1R", 100)), sink.Replies);
        Assert.AreEqual("", sink.Input);
        Assert.ThrowsExactly<InvalidOperationException>(() => surface.Write("extra"u8));
        Assert.ThrowsExactly<InvalidOperationException>(() => surface.Connect((_, b) => new Sink(b)));
    }

    [TestMethod]
    public async Task FailedFactoryWakesWorkersAndFaultsOnlyOnce()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        int faults = 0;
        surface.Faulted += (_, _) => faults++;
        Task? worker = null;
        Assert.ThrowsExactly<IOException>(() => surface.Connect<Sink>((_, binding) =>
        {
            worker = StartWaitingWriter(binding, "\x1b[6n"u8.ToArray());
            throw new IOException();
        }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.ThrowsExactly<InvalidOperationException>(surface.Reset);
        Assert.AreEqual(0, faults);
        ui.Dequeue()();
        Assert.AreEqual(1, faults);
        Assert.IsEmpty(ui);
    }

    [TestMethod]
    public void ReentryIsRejectedAndSinkFailureIsTerminal()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        int faults = 0;
        surface.Faulted += (_, _) => faults++;
        var sink = surface.Connect((_, b) => new Sink(b));
        sink.OnReply = () => Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt("x"u8));
        sink.Binding.WriteVt("\x1b[6n"u8);
        sink.OnReply = () => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => sink.Binding.WriteVt("x\x1b[6n"u8));
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt("x"u8));
        Assert.AreEqual("x", surface.ReadViewportRow(0));
        Assert.AreEqual(0, faults);
        while (ui.TryDequeue(out var callback)) callback();
        Assert.AreEqual(1, faults);
    }

    [TestMethod]
    public void NativeReplyOverflowRetiresStreamWithoutRetry()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        int faults = 0;
        surface.Faulted += (_, _) => faults++;
        var sink = surface.Connect((_, b) => new Sink(b));
        var flood = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt(flood));
        Assert.ThrowsExactly<InvalidOperationException>(sink.Binding.Reset);
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt("x"u8));
        while (ui.TryDequeue(out var callback)) callback();
        Assert.AreEqual(1, faults);
        Assert.AreEqual("", sink.Replies);
    }

    [TestMethod]
    public void DetachLeavesStateReadableButDisposalEndsViewOperations()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        var sink = surface.Connect((_, b) => new Sink(b));
        sink.Binding.WriteVt("before"u8);
        sink.Binding.Dispose();
        sink.Binding.Reset();
        sink.Binding.WriteVt("after"u8);
        Assert.AreEqual("before", surface.ReadViewportRow(0));
        surface.Dispose();
        sink.Binding.Reset();
        sink.Binding.WriteVt("after"u8);
        Assert.ThrowsExactly<ObjectDisposedException>(() => surface.Write(""u8));
        Assert.ThrowsExactly<ObjectDisposedException>(() => surface.Connect((_, b) => new Sink(b)));
        Assert.ThrowsExactly<ObjectDisposedException>(surface.Reset);
        Assert.ThrowsExactly<ObjectDisposedException>(() => surface.ResizeGrid(new(1, 1)));
        Assert.ThrowsExactly<ObjectDisposedException>(() => surface.ReadViewportRow(0));
    }

    [TestMethod]
    public async Task ConcurrentDisposeLetsTrailingOutputFinishSafely()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        var sink = surface.Connect((_, b) => new Sink(b));
        using var entered = new ManualResetEventSlim();
        var worker = Task.Run(() =>
        {
            sink.Binding.WriteVt("first"u8);
            entered.Set();
            for (int i = 0; i < 5000; ++i) sink.Binding.WriteVt("more"u8);
            sink.Binding.Reset();
        });
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
        surface.Dispose();
        await worker.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public void CoverageSuppressesOnlyUserInputAndHiddenGridClaims()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        var up = new KeyEvent { Code = PhysicalKey.ArrowUp, VirtualKey = 38, ScanCode = 72, Extended = 1 };
        void Input()
        {
            surface.SendKey(up);
            surface.SendPaste("字"u8);
        }
        surface.InputMode = TerminalInputMode.Vt;
        Input(); // unconnected
        var sink = surface.Connect((_, b) => new Sink(b));
        surface.IsWindowActive = true;
        surface.HasFocus = true;
        surface.IsHidden = true;
        surface.ResizeGrid(new(10, 30));
        surface.ResizeGrid(new(12, 40));
        sink.Binding.WriteVt("\x1b[?2004;9001h\x1b[6n"u8);
        Input();
        Assert.IsEmpty(sink.Grids);
        surface.IsInputEnabled = false;
        surface.IsHidden = false;
        surface.IsHidden = false;
        Assert.AreEqual(new TerminalGridSize(12, 40), sink.Grids.Single());
        sink.Binding.WriteVt("\x1b[6n"u8);
        Input();
        surface.InputMode = TerminalInputMode.Disabled;
        surface.IsInputEnabled = true;
        sink.Binding.WriteVt("\x1b[6n"u8);
        Input();
        Assert.AreEqual("", sink.Input);
        Assert.AreEqual("\x1b[1;1R\x1b[1;1R\x1b[1;1R", sink.Replies);
        CollectionAssert.AreEqual(new[] { true, false, true }, sink.Focus);
        surface.InputMode = TerminalInputMode.Vt;
        Input();
        Assert.AreEqual("\x1b[A\x1b[200~字\x1b[201~", sink.Input);
        surface.InputMode = TerminalInputMode.Win32WhenRequested;
        surface.SendKey(up);
        Assert.EndsWith("\x1b[38;72;0;1;256;1_", sink.Input);
        sink.Binding.Dispose();
        var sent = sink.Input;
        Input();
        Assert.AreEqual(sent, sink.Input);
    }

    [TestMethod]
    public void InitialFocusCanUsePublishedBindingAndDetachedGridCannotReportFocus()
    {
        using var surface = new SurfaceController(ui.Enqueue) { HasFocus = true, IsWindowActive = true };
        var sink = surface.Connect((_, b) => new Sink(b) { OnFocus = () => b.WriteVt("published"u8) });
        Assert.AreEqual("published", surface.ReadViewportRow(0));
        surface.IsHidden = true;
        surface.ResizeGrid(new(31, 81));
        sink.OnResize = sink.Binding.Dispose;
        surface.IsHidden = false;
        CollectionAssert.AreEqual(new[] { true, false }, sink.Focus);
    }

    [TestMethod]
    public void ViewResetCannotInterruptDeliveryOfAConnectedWrite()
    {
        using var surface = new SurfaceController(ui.Enqueue);
        var sink = surface.Connect((_, binding) => new Sink(binding));
        sink.OnReply = () => Assert.ThrowsExactly<InvalidOperationException>(surface.Reset);
        sink.Binding.WriteVt("x\x1b[6n"u8);
        Assert.AreEqual("x", surface.ReadViewportRow(0));
        surface.Reset();
        Assert.AreEqual("", surface.ReadViewportRow(0));
    }
}
