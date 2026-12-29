using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class SurfaceControllerTests
{
    private readonly Queue<Action> ui = new();

    private readonly HeadlessPresentation display = new();

    private void Dispatch()
    {
        while (ui.TryDequeue(out var callback)) callback();
    }

    [TestMethod]
    public void BurstsCoalesceToOneCommittedFrameWithPhysicalPixelsAndFocus()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.SetViewport(new(200, 100, 1, 1));
        controller.Write("\x1b[48;2;18;52;86m "u8);
        Dispatch();
        controller.Write(" \x1b[0m"u8);
        Dispatch();
        Assert.AreEqual(1, display.Requests);
        display.Tick();
        Assert.AreEqual(controller.State, display.Last.State);
        Assert.AreEqual(0xff123456u, display.Pixels[0]);
        int cell = (int)controller.State.CellSize.WidthPx;
        int cursorCenter = 200 * 3 + 2 * cell + 3;
        Assert.AreEqual(0xffffffffu, display.Pixels[2 * cell]);
        Assert.AreEqual(0xff0c0c0cu, display.Pixels[cursorCenter]);
        controller.HasFocus = true;
        Dispatch();
        Assert.IsNull(display.Pending);
        controller.IsWindowActive = true;
        Dispatch();
        display.Tick();
        Assert.AreEqual(0xffffffffu, display.Pixels[cursorCenter]);
        Assert.IsFalse(display.Forced);
        controller.IsWindowActive = false;
        Dispatch();
        display.Tick();
        Assert.AreEqual(0xff0c0c0cu, display.Pixels[cursorCenter]);
    }

    [TestMethod]
    public void OnlyVisibleNonemptyViewsKeepLeasesAndCanceledTicksCannotReachFreshLeases()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        var sink = controller.Connect((_, b) => new Sink(b));
        Viewport bounds = new(200, 100, 1, 1);
        Assert.AreEqual(0, display.ActiveLeases);
        controller.SetViewport(bounds);
        Dispatch();
        display.Tick();
        foreach (var stop in new Action[] { () => controller.IsHidden = true, () => controller.SetViewport(null),
            () => controller.SetViewport(new(0, 100, 1, 1)), () => controller.SetViewport(new(200, 0, 1, 1)) })
        {
            sink.Binding.WriteVt("\rX"u8);
            Dispatch();
            var stale = display.Pending!;
            int draws = display.Presents;
            stop();
            Assert.AreEqual(0, display.ActiveLeases);
            Assert.IsNull(display.Pending);
            sink.Replies = "";
            sink.Binding.WriteVt("Y\x1b[6n"u8);
            Dispatch();
            Assert.AreEqual("\x1b[1;3R", sink.Replies);
            Assert.IsNull(display.Pending);
            if (controller.IsHidden) controller.IsHidden = false;
            else controller.SetViewport(bounds);
            Assert.AreEqual(1, display.ActiveLeases);
            stale();
            Assert.AreEqual(draws, display.Presents);
            Dispatch();
            display.Tick();
            Assert.IsTrue(display.Forced);
            Assert.AreEqual(controller.State, display.Last.State);
        }
        controller.IsHidden = true;
        controller.IsHidden = false;
        display.Tick(); // No new output or size change needed.
        Assert.IsTrue(display.Forced);
        sink.Binding.WriteVt("pending"u8);
        Dispatch();
        var afterDispose = display.Pending!;
        controller.Dispose();
        int before = display.Presents;
        afterDispose();
        Assert.AreEqual(before, display.Presents);
        Assert.IsNull(display.Pending);
        Assert.AreEqual(0, display.ActiveLeases);
    }

    [TestMethod]
    public void SynchronizedOutputUpdatesStateWithoutPollingOrPresentingUntilRelease()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        int changes = 0;
        controller.StateChanged += (_, _) => changes++;
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.Tick();
        controller.Write("before"u8);
        Dispatch();
        var stale = display.Pending!;
        controller.Write("\x1b[?2026h"u8);
        controller.Write(" held"u8);
        Dispatch();
        Assert.AreEqual(3, changes);
        Assert.IsTrue(controller.State.RenderHold);
        Assert.AreEqual("before held", controller.ReadViewportRow(0));
        Assert.IsNull(display.Pending);
        stale();
        controller.SetViewport(new(210, 110, 1, 1));
        controller.IsHidden = true;
        controller.IsHidden = false;
        controller.Write("!"u8);
        Dispatch();
        Assert.AreEqual(4, changes);
        Assert.AreEqual(2, display.Requests);
        Assert.AreEqual(1, display.Presents);
        Assert.IsNull(display.Pending);
        controller.Write("\x1b[?2026l"u8);
        Dispatch();
        display.Tick();
        Assert.AreEqual(controller.State, display.Last.State);
        Assert.IsTrue(display.Forced);
        Assert.HasCount(210 * 110, display.Pixels);
        Assert.IsNull(display.Pending);
    }

    [TestMethod]
    public void WorkerCanFinishWritesAndRepliesInsidePresentAndLeaseTeardown()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        var sink = controller.Connect((_, b) => new Sink(b));
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.OnPresent = display.OnDispose = () => Task.Run(() => sink.Binding.WriteVt("x\x1b[6n"u8))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        display.Tick();
        Assert.AreEqual("\x1b[1;2R", sink.Replies);
        controller.IsHidden = true;
        Assert.AreEqual("\x1b[1;2R\x1b[1;3R", sink.Replies);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void GraphicsFailureRetiresOnlyPresentationAndRetriesDeviceLossOnce(bool lost, bool recover)
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        var sink = controller.Connect((_, b) => new Sink(b));
        var failures = new List<TerminalPresentationFailedEventArgs>();
        controller.PresentationFailed += (_, e) => failures.Add(e);
        controller.Faulted += (_, _) => Assert.Fail("VT stream faulted");
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.Tick();
        display.Failures.Enqueue(lost ? NativeMethods.Status.DeviceLost : NativeMethods.Status.RenderFailed);
        sink.Binding.WriteVt("X"u8);
        Dispatch();
        display.Tick();
        Assert.AreEqual(0, display.ActiveLeases);
        if (lost)
        {
            Assert.IsEmpty(failures);
            if (!recover) display.Failures.Enqueue(NativeMethods.Status.DeviceLost);
            display.Tick();
            Assert.IsTrue(display.Forced);
        }
        Assert.IsNull(display.Pending);
        sink.Binding.WriteVt("Y\x1b[6n"u8);
        Dispatch();
        Assert.AreEqual("\x1b[1;3R", sink.Replies);
        if (recover)
        {
            Assert.IsEmpty(failures);
        }
        else
        {
            var failure = failures.Single();
            Assert.AreEqual(lost, failure.IsDeviceLost);
            Assert.AreEqual(unchecked((int)0x80004005), failure.HResult);
            Assert.IsFalse(string.IsNullOrEmpty(failure.Message));
            Assert.IsNull(display.Pending);
            Assert.AreEqual(0, display.ActiveLeases);
            if (lost) controller.SetViewport(new(201, 100, 1, 1));
            else
            {
                controller.IsHidden = true;
                controller.IsHidden = false;
            }
            Dispatch();
        }
        Assert.AreEqual(1, display.ActiveLeases);
        display.Tick();
        Assert.AreEqual(controller.State, display.Last.State);
    }

    [TestMethod]
    public void UnloadingOrCollapsingAfterStreamFailureStillCancelsAndReleases()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        var sink = controller.Connect((_, b) => new Sink(b));
        controller.SetViewport(new(200, 100, 1, 1));
        sink.OnReply = () => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => sink.Binding.WriteVt("\x1b[6n"u8));
        controller.SetViewport(new(200, 0, 1, 1));
        Assert.IsNull(display.Pending);
        Assert.AreEqual(0, display.ActiveLeases);
        controller.SetViewport(null);
        controller.IsHidden = true;
        Dispatch();
    }

    [TestMethod]
    public void ConcurrentReplyOverflowDuringPresentIsOnlyAStreamFault()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        var sink = controller.Connect((_, b) => new Sink(b));
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        controller.PresentationFailed += (_, _) => Assert.Fail("A stream fault is not a graphics failure.");
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        var flood = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
        display.OnPresent = () => Task.Run(() =>
            Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt(flood)))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        display.Tick();
        Dispatch();
        Assert.AreEqual(1, faults);
        Assert.AreEqual(0, display.ActiveLeases);
    }

    [TestMethod]
    public void RevealAfterCollapsedLayoutWaitsForCurrentMeasurementBeforeNotifyingSink()
    {
        using var controller = new SurfaceController(ui.Enqueue, display) { HasFocus = true, IsWindowActive = true };
        controller.SetViewport(new(300, 200, 1, 1));
        controller.IsHidden = true;
        controller.SetViewport(null);
        var sink = controller.Connect((_, b) => new Sink(b));
        controller.IsHidden = false;
        Assert.IsEmpty(sink.Notifications);
        Assert.AreEqual(0, display.ActiveLeases);
        controller.SetViewport(new(1, 1, 2, 2));
        var cell = controller.State.CellSize;
        CollectionAssert.AreEqual(new object[] { cell, new TerminalGridSize(1, 1), true }, sink.Notifications);
        Dispatch();
        display.Tick();
        Assert.IsTrue(display.Forced);
    }

    [TestMethod]
    public void MeasurementFailureReleasesTheLeaseAndLeavesTheStreamReadyForLayoutRetry()
    {
        bool fail = false;
        NativeMethods.Status Measure(SurfaceHandle surface, in Viewport viewport, out NativeMethods.LayoutResult result)
        {
            if (!fail) return NativeMethods.SetViewport(surface, in viewport, out result);
            result = new() { GraphicsHR = unchecked((int)0x88985002) };
            return NativeMethods.Status.RenderFailed;
        }

        using var controller = new SurfaceController(ui.Enqueue, display, Measure);
        var sink = controller.Connect((_, b) => new Sink(b));
        var failures = new List<TerminalPresentationFailedEventArgs>();
        controller.PresentationFailed += (_, e) => failures.Add(e);
        controller.Faulted += (_, _) => Assert.Fail("Measurement failure retired the stream");
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.Tick();
        var before = controller.State;
        fail = true;
        controller.SetViewport(new(300, 200, 2, 2));
        Assert.AreEqual(0, display.ActiveLeases);
        Assert.IsFalse(failures.Single().IsDeviceLost);
        Assert.AreEqual(unchecked((int)0x88985002), failures.Single().HResult);
        Assert.AreEqual(before, controller.State);
        sink.Binding.WriteVt("X\x1b[6n"u8);
        Dispatch();
        Assert.AreEqual("\x1b[1;2R", sink.Replies);
        Assert.IsNull(display.Pending);
        fail = false;
        controller.SetViewport(new(300, 200, 2, 2));
        Dispatch();
        display.Tick();
        Assert.IsTrue(display.Forced);
        Assert.AreEqual(controller.State, display.Last.State);
        Assert.HasCount(300 * 200, display.Pixels);
    }

    [TestMethod]
    public void WarmPanesShareOnlyTheActiveAndBackstageLeases()
    {
        using var first = new SurfaceController(ui.Enqueue, display);
        using var second = new SurfaceController(ui.Enqueue, display) { IsHidden = true };
        using var third = new SurfaceController(ui.Enqueue, display) { IsHidden = true };
        using var backstage = new SurfaceController(ui.Enqueue, display) { IsHidden = true };
        var panes = new[] { first, second, third };
        var sinks = panes.Select(pane => pane.Connect((_, b) => new Sink(b))).ToArray();
        Viewport bounds = new(200, 100, 1, 1);
        foreach (var pane in panes) pane.SetViewport(bounds);
        backstage.SetViewport(bounds);
        Dispatch();
        Assert.AreEqual(1, display.ActiveLeases);
        backstage.IsHidden = false;
        Assert.AreEqual(2, display.ActiveLeases);
        display.Tick();
        Assert.AreEqual(2, display.Presents);
        for (int i = 0; i < panes.Length; i++)
        {
            panes[i].IsHidden = true;
            Assert.AreEqual(1, display.ActiveLeases);
            panes[(i + 1) % panes.Length].IsHidden = false;
            sinks[i].Binding.WriteVt("warm\x1b[6n"u8);
            Dispatch();
            Assert.AreEqual("\x1b[1;5R", sinks[i].Replies);
            Assert.AreEqual(2, display.ActiveLeases);
            display.Tick();
            Assert.AreEqual(3 + i, display.Presents);
        }
        foreach (var pane in panes) Assert.AreEqual("warm", pane.ReadViewportRow(0));
        backstage.IsHidden = true;
        Assert.AreEqual(1, display.ActiveLeases);
        first.SetViewport(null);
        Assert.AreEqual(0, display.ActiveLeases);
    }

    [TestMethod]
    public void ReadOnlyViewReadsThroughImmediatelyAndCoalescesNotifications()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        Assert.AreEqual(new TerminalGridSize(30, 80), controller.State.GridSize);
        int changes = 0;
        controller.StateChanged += (_, _) => changes++;
        controller.Write("\x1b[2;1H"u8);
        controller.Write("字\x1b[6n"u8);
        Assert.AreEqual("字", controller.ReadViewportRow(1));
        Assert.AreEqual(new TerminalCursor(2, 1, true, false), controller.State.Cursor);
        Assert.AreEqual(0, changes);
        ui.Dequeue()();
        Assert.AreEqual(1, changes);
        Assert.IsEmpty(ui);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.Connect((_, b) => new Sink(b)));
        controller.Reset();
        Assert.AreEqual("", controller.ReadViewportRow(1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => controller.ReadViewportRow(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalGridSize(0, 10));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalGridSize(10, 65536));
    }

    private sealed class Sink(ITerminalViewBinding binding) : ITerminalByteSink
    {
        public ITerminalViewBinding Binding => binding;
        public string Replies = "";
        public string Input = "";
        public List<object> Notifications { get; } = [];
        public IEnumerable<TerminalGridSize> Grids => Notifications.OfType<TerminalGridSize>();
        public bool[] Focus => Notifications.OfType<bool>().ToArray();
        public Action? OnFocus, OnResize, OnMeasure;
        public void OnCellMeasured(TerminalCellSize cell)
        {
            Notifications.Add(cell);
            OnMeasure?.Invoke();
        }
        public void OnGridResized(TerminalGridSize grid)
        {
            Notifications.Add(grid);
            OnResize?.Invoke();
        }
        public void OnFocusChanged(bool focused)
        {
            Notifications.Add(focused);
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

    private static Viewport Grid(SurfaceController controller, uint rows, uint columns)
    {
        var cell = controller.State.CellSize;
        return new(columns * cell.WidthPx, rows * cell.HeightPx, 1, 1);
    }

    [TestMethod]
    public async Task ConnectPublishesBeforeEarlyWorkerCanDeliverReplies()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var grid = new TerminalGridSize(20, 40);
        controller.SetViewport(Grid(controller, 20, 40));
        Task<int>? worker = null;
        var sink = controller.Connect((state, binding) =>
        {
            Assert.AreEqual(grid, state.GridSize);
            worker = StartWaitingWriter(binding, Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 100))));
            return new Sink(binding);
        });
        var thread = await worker!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(thread, sink.ReplyThread);
        Assert.AreEqual(string.Concat(Enumerable.Repeat("\x1b[1;1R", 100)), sink.Replies);
        Assert.AreEqual("", sink.Input);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.Write("extra"u8));
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.Connect((_, b) => new Sink(b)));
    }

    [TestMethod]
    public async Task FailedFactoryWakesWorkersAndFaultsOnlyOnce()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        Task? worker = null;
        Assert.ThrowsExactly<IOException>(() => controller.Connect<Sink>((_, binding) =>
        {
            worker = StartWaitingWriter(binding, "\x1b[6n"u8.ToArray());
            throw new IOException();
        }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.ThrowsExactly<InvalidOperationException>(controller.Reset);
        Assert.AreEqual(0, faults);
        ui.Dequeue()();
        Assert.AreEqual(1, faults);
        Assert.IsEmpty(ui);
    }

    [TestMethod]
    public void ReentryIsRejectedAndSinkFailureIsTerminal()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        var sink = controller.Connect((_, b) => new Sink(b));
        sink.OnReply = () => Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt("x"u8));
        sink.Binding.WriteVt("\x1b[6n"u8);
        sink.OnReply = () => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => sink.Binding.WriteVt("x\x1b[6n"u8));
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt("x"u8));
        Assert.AreEqual("x", controller.ReadViewportRow(0));
        Assert.AreEqual(0, faults);
        while (ui.TryDequeue(out var callback)) callback();
        Assert.AreEqual(1, faults);
    }

    [TestMethod]
    public void NativeReplyOverflowRetiresStreamWithoutRetry()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        var sink = controller.Connect((_, b) => new Sink(b));
        var flood = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt(flood));
        Assert.ThrowsExactly<InvalidOperationException>(sink.Binding.Reset);
        Assert.ThrowsExactly<InvalidOperationException>(controller.Reset);
        var retired = controller.State;
        controller.SetViewport(new(320, 200, 1, 1));
        Assert.AreEqual(retired, controller.State);
        controller.SendPaste("suppressed"u8);
        controller.IsWindowActive = true;
        controller.HasFocus = true;
        Assert.AreEqual("", sink.Input);
        Assert.IsEmpty(sink.Focus);
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.WriteVt("x"u8));
        while (ui.TryDequeue(out var callback)) callback();
        Assert.AreEqual(1, faults);
        Assert.AreEqual("", sink.Replies);
    }

    [TestMethod]
    public void DetachLeavesStateReadableButDisposalEndsViewOperations()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var sink = controller.Connect((_, b) => new Sink(b));
        sink.Binding.WriteVt("before"u8);
        sink.Binding.Dispose();
        sink.Binding.Reset();
        sink.Binding.WriteVt("after"u8);
        Assert.AreEqual("before", controller.ReadViewportRow(0));
        controller.Dispose();
        sink.Binding.Reset();
        sink.Binding.WriteVt("after"u8);
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.Write(""u8));
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.Connect((_, b) => new Sink(b)));
        Assert.ThrowsExactly<ObjectDisposedException>(controller.Reset);
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.SetViewport(new(1, 1, 1, 1)));
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.ReadViewportRow(0));
    }

    [TestMethod]
    public async Task ConcurrentDisposeLetsTrailingOutputFinishSafely()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var sink = controller.Connect((_, b) => new Sink(b));
        using var entered = new ManualResetEventSlim();
        var worker = Task.Run(() =>
        {
            sink.Binding.WriteVt("first"u8);
            entered.Set();
            for (int i = 0; i < 5000; ++i) sink.Binding.WriteVt("more"u8);
            sink.Binding.Reset();
        });
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
        controller.Dispose();
        await worker.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public void CoverageSuppressesOnlyUserInputAndHiddenGridClaims()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var up = new KeyEvent { Code = PhysicalKey.ArrowUp, VirtualKey = 38, ScanCode = 72, Extended = 1 };
        void Input()
        {
            controller.SendKey(up);
            controller.SendPaste("字"u8);
        }
        controller.InputMode = TerminalInputMode.Vt;
        Input(); // unconnected
        var sink = controller.Connect((_, b) => new Sink(b));
        controller.IsWindowActive = true;
        controller.HasFocus = true;
        controller.IsHidden = true;
        controller.SetViewport(Grid(controller, 10, 30));
        controller.SetViewport(Grid(controller, 12, 40));
        sink.Binding.WriteVt("\x1b[?2004;9001h\x1b[6n"u8);
        Input();
        Assert.IsEmpty(sink.Grids);
        controller.IsInputEnabled = false;
        controller.IsHidden = false;
        controller.IsHidden = false;
        Assert.AreEqual(new TerminalGridSize(12, 40), sink.Grids.Single());
        sink.Binding.WriteVt("\x1b[6n"u8);
        Input();
        controller.InputMode = TerminalInputMode.Disabled;
        controller.IsInputEnabled = true;
        sink.Binding.WriteVt("\x1b[6n"u8);
        Input();
        Assert.AreEqual("", sink.Input);
        Assert.AreEqual("\x1b[1;1R\x1b[1;1R\x1b[1;1R", sink.Replies);
        CollectionAssert.AreEqual(new[] { true, false, true }, sink.Focus);
        controller.InputMode = TerminalInputMode.Vt;
        Input();
        Assert.AreEqual("\x1b[A\x1b[200~字\x1b[201~", sink.Input);
        controller.InputMode = TerminalInputMode.Win32WhenRequested;
        controller.SendKey(up);
        Assert.EndsWith("\x1b[38;72;0;1;256;1_", sink.Input);
        sink.Binding.Dispose();
        var sent = sink.Input;
        Input();
        Assert.AreEqual(sent, sink.Input);
    }

    [TestMethod]
    public void RevealReportsSettledMetricsThenGridThenFocusAndDeduplicatesIndependently()
    {
        using var controller = new SurfaceController(ui.Enqueue) { IsHidden = true, HasFocus = true, IsWindowActive = true };
        var sink = controller.Connect((_, b) => new Sink(b));
        controller.SetViewport(Grid(controller, 5, 10));
        controller.SetViewport(new(1, 1, 1, 1));
        Assert.IsEmpty(sink.Notifications);
        controller.IsHidden = false;
        var cell = controller.State.CellSize;
        CollectionAssert.AreEqual(new object[] { cell, new TerminalGridSize(1, 1), true }, sink.Notifications);
        sink.Notifications.Clear();
        controller.SetViewport(new(1, 1, 2, 2));
        var scaled = controller.State.CellSize;
        Assert.AreNotEqual(cell, scaled);
        controller.SetViewport(new(2, 2, 2, 2));
        controller.SetViewport(new(2, 2, 2, 2));
        CollectionAssert.AreEqual(new object[] { scaled }, sink.Notifications);
    }

    [TestMethod]
    public void DetachingDuringInitialMeasurementSuppressesGridAndFocus()
    {
        using var controller = new SurfaceController(ui.Enqueue) { IsHidden = true, HasFocus = true, IsWindowActive = true };
        var sink = controller.Connect((_, b) => new Sink(b) { OnMeasure = b.Dispose });
        controller.SetViewport(Grid(controller, 10, 30));
        controller.IsHidden = false;
        Assert.AreEqual(1, sink.Notifications.Count);
        Assert.IsEmpty(sink.Grids);
        Assert.IsEmpty(sink.Focus);
    }

    [TestMethod]
    public void InitialFocusCanUsePublishedBindingAndDetachedGridCannotReportFocus()
    {
        using var controller = new SurfaceController(ui.Enqueue) { HasFocus = true, IsWindowActive = true };
        var sink = controller.Connect((_, b) => new Sink(b) { OnFocus = () => b.WriteVt("published"u8) });
        Assert.AreEqual("published", controller.ReadViewportRow(0));
        controller.IsHidden = true;
        controller.SetViewport(Grid(controller, 31, 81));
        sink.OnResize = sink.Binding.Dispose;
        controller.IsHidden = false;
        CollectionAssert.AreEqual(new[] { true, false }, sink.Focus);
    }

    [TestMethod]
    public void ViewResetCannotInterruptDeliveryOfAConnectedWrite()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var sink = controller.Connect((_, binding) => new Sink(binding));
        sink.OnReply = () => Assert.ThrowsExactly<InvalidOperationException>(controller.Reset);
        sink.Binding.WriteVt("x\x1b[6n"u8);
        Assert.AreEqual("x", controller.ReadViewportRow(0));
        controller.Reset();
        Assert.AreEqual("", controller.ReadViewportRow(0));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedOpenSurvivesImmediateTeardown(bool disposeView)
    {
        using var controller = new SurfaceController(ui.Enqueue);
        ITerminalViewBinding? inbound = null;
        Task? worker = null;
        Assert.ThrowsExactly<IOException>(() => controller.Connect<Sink>((_, binding) =>
        {
            inbound = binding;
            worker = StartWaitingWriter(binding, "pending"u8.ToArray());
            throw new IOException();
        }));
        if (disposeView) controller.Dispose();
        else inbound!.Dispose();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker!.WaitAsync(TimeSpan.FromSeconds(5)));
        // This second call deterministically observes the state a delayed waiter sees.
        Assert.ThrowsExactly<InvalidOperationException>(() => inbound!.WriteVt("late"u8));
        Assert.ThrowsExactly<InvalidOperationException>(inbound!.Reset);
    }

    [TestMethod]
    public void CallerValidationDoesNotRetireTheSurface()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => controller.SetViewport(new(16385, 100, 1, 1)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => controller.ReadViewportRow(30));
        controller.SetViewport(Grid(controller, 12, 40));
        controller.Reset();
        controller.Write("still active"u8);
        Assert.AreEqual("still active", controller.ReadViewportRow(0));
        while (ui.TryDequeue(out var callback)) callback();
        Assert.AreEqual(0, faults);
    }
}
