using System.Collections.Concurrent;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class TerminalPointerTests
{
    private const uint DefaultSelection = 0xff264f78u;
    private readonly ConcurrentQueue<Action> ui = new();
    private readonly HeadlessPresentation display = new();
    private readonly FakePointerPlatform platform = new();
    private bool captured;
    private static readonly Viewport Panel = new(320, 120, 1, 1);
    private static readonly byte[] History = Encoding.UTF8.GetBytes(string.Join("\r\n",
        Enumerable.Range(0, 40).Select(i => $"\x1b[48;2;32;64;{i}m \x1b[0mrow {i:D2}")));

    private SurfaceController Create()
    {
        var view = new SurfaceController(ui.Enqueue, display, pointerPlatform: platform);
        view.SetViewport(Panel);
        return view;
    }

    private ITerminalViewBinding OpenHistory(SurfaceController view)
    {
        var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write(History);
        Draw();
        return source;
    }

    private void Dispatch()
    {
        while (ui.TryDequeue(out var action)) action();
    }

    private void Draw()
    {
        Dispatch();
        display.Tick();
    }

    private void AssertCommittedTopRow(SurfaceController view, ulong offset)
    {
        Assert.AreEqual(offset, view.PresentedState!.Value.Scrollbar.Offset);
        Assert.AreEqual(display.Last.State, view.PresentedState);
        // The first column precedes the drag endpoint and retains its row marker.
        Assert.AreEqual(0xff204000u | (uint)offset, display.Pixels[0]);
    }

    private IDisposable Capture(SurfaceController view)
    {
        Assert.IsFalse(captured);
        captured = true;
        return new PointerLease(() =>
        {
            Assert.IsTrue(captured);
            captured = false;
            view.PointerCanceled(1); // WinUI can synchronously report PointerCaptureLost.
        });
    }

    private bool Press(SurfaceController view, PointerPosition point, bool alt = false)
        => view.PointerPressed(1, point, alt, () => { }, () => Capture(view));

    private void Click(SurfaceController view, PointerPosition point)
    {
        platform.TimeNs += 100_000_000;
        Assert.IsTrue(Press(view, point));
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(1, point, leftButtonPressed: false));
        Assert.IsFalse(captured);
    }

    [TestMethod]
    public void NormalReleasePreservesWordAndLineClicksAndSelectionPaintsOnlyOnCommit()
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write("hello world"u8);
        Draw();
        var original = display.Pixels;
        var point = new PointerPosition(2, 8);
        Click(view, point);
        Assert.AreEqual("", view.ReadSelectedText());
        Click(view, point);
        Assert.IsTrue(view.State.HasSelection);
        Assert.AreEqual("hello", view.ReadSelectedText());
        Assert.IsFalse(view.PresentedState!.Value.HasSelection);
        Assert.AreSame(original, display.Pixels);
        Draw();
        Assert.IsTrue(view.PresentedState!.Value.HasSelection);
        Assert.AreEqual(DefaultSelection, display.Pixels[0]);
        Click(view, point);
        Assert.AreEqual("hello world", view.ReadSelectedText());
        view.ClearSelection();
        Assert.IsFalse(view.State.HasSelection);
        Assert.AreEqual("", view.ReadSelectedText());
        Assert.AreEqual(DefaultSelection, display.Pixels[0]);
        Draw();
        CollectionAssert.AreEqual(original, display.Pixels);
    }

    [TestMethod]
    [DataRow(32, "start --------------------- soft")]
    [DataRow(10, "start soft")]
    public void PlaygroundSelectionSampleSplitsOneWordAcrossTheFirstTwoRows(int columns, string firstRow)
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        var cell = view.State.CellSize;
        view.SetViewport(Panel with { WidthPx = (uint)columns * cell.WidthPx });
        source.Write(Specimen.Selection(view.State.GridSize.Columns));
        view.ScrollToTop();
        Draw();
        Assert.AreEqual(firstRow, view.ReadViewportRow(0));
        Assert.AreEqual("wrap end", view.ReadViewportRow(1));
        var point = new PointerPosition(cell.WidthPx / 2.0, cell.HeightPx * 1.5);
        foreach (var expected in new[] { "", "softwrap", firstRow + "wrap end" })
        {
            Click(view, point);
            Assert.AreEqual(expected, view.ReadSelectedText());
        }
    }

    [TestMethod]
    public void PlaygroundSelectionHistoryHasAlignedBoxColumnsAndAnEndMarker()
    {
        using var view = Create();
        var sample = view.Connect(TerminalStreamKind.Empty, (_, b) => new Specimen(b, TerminalInputMode.Disabled));
        sample.Binding.Write(Specimen.Selection(view.State.GridSize.Columns));
        Draw();
        var state = display.Last.State;
        Assert.AreEqual(503UL, state.Scrollbar.TotalRows);
        Assert.AreEqual("END", view.ReadViewportRow(state.GridSize.Rows - 1));
        var (width, height) = state.CellSize;
        Assert.IsTrue(Press(view, new(6 * width + 0.1, height / 2.0), alt: true));
        var end = new PointerPosition(11 * width - 0.1, 2.5 * height);
        Assert.IsTrue(view.PointerUpdated(1, end, leftButtonPressed: true));
        Assert.IsTrue(view.PointerUpdated(1, end, leftButtonPressed: false));
        Assert.AreEqual("alpha\nalpha\nalpha", view.ReadSelectedText());
    }

    [TestMethod]
    public void DragTimerUsesLatestPointAndIgnoresQueuedTicksAcrossBandAndCaptureChanges()
    {
        using var view = Create();
        using var source = OpenHistory(view);
        var before = display.Last.State;
        var offset = before.Scrollbar.Offset;
        var pixels = display.Pixels;
        var inside = new PointerPosition(2, 40);
        Assert.IsTrue(Press(view, inside));
        Assert.IsTrue(view.PointerUpdated(1, new(20, 0), leftButtonPressed: true));
        var slow = platform.Tick;
        Assert.IsNotNull(slow);
        var interval = platform.IntervalMs;
        Assert.IsTrue(view.PointerUpdated(1, new(20, -90), leftButtonPressed: true));
        Assert.IsTrue(platform.IntervalMs > 0 && platform.IntervalMs < interval);
        slow();
        Assert.AreEqual(offset, view.State.Scrollbar.Offset);
        var fast = platform.Tick;
        Assert.IsNotNull(fast);
        fast();
        Assert.AreEqual(offset - 1, view.State.Scrollbar.Offset);
        Assert.IsTrue(view.State.HasSelection);
        Assert.AreEqual(before, view.PresentedState);
        Assert.AreSame(pixels, display.Pixels);
        Draw();
        AssertCommittedTopRow(view, offset - 1);
        Assert.IsTrue(display.Pixels.Contains(DefaultSelection));
        Assert.IsTrue(view.PointerUpdated(1, inside, leftButtonPressed: true));
        Assert.IsNull(platform.Tick);
        Assert.IsTrue(view.PointerUpdated(1, new(20, -90), leftButtonPressed: true));
        fast();
        Assert.AreEqual(offset - 1, view.State.Scrollbar.Offset);
        var stale = platform.Tick;
        Assert.IsNotNull(stale);
        view.PointerCanceled(1);
        Assert.IsNull(platform.Tick);
        Assert.IsFalse(captured);
        Assert.IsTrue(Press(view, inside));
        Assert.IsTrue(view.PointerUpdated(1, new(20, 0), leftButtonPressed: true));
        stale();
        Assert.AreEqual(offset - 1, view.State.Scrollbar.Offset);
        Assert.IsTrue(view.PointerUpdated(1, new(20, 0), leftButtonPressed: false));
        Assert.IsNull(platform.Tick);
        Assert.IsFalse(captured);
    }

    public enum Interruption { Hidden, Covered, Unloaded, Disposed, DeviceLost, Faulted, WorkerFault }

    private sealed class Sink(ITerminalViewBinding binding, TerminalInputMode mode) : ITerminalByteSink
    {
        public ITerminalViewBinding Binding => binding;
        public TerminalInputMode InputMode => mode;
        public Action? OnReply { get; set; }
        public void SendProtocolReply(ReadOnlySpan<byte> bytes) => OnReply?.Invoke();
        public Action<bool>? OnFocus { get; set; }
        public void OnFocusChanged(bool focused, ReadOnlySpan<byte> report) => OnFocus?.Invoke(focused);
        public void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind) => Assert.Fail();
    }

    [TestMethod]
    public void RestoringEligibilityDuringCaptureLossCannotReviveAKeyboardPaste()
    {
        var layout = new FakeKeyboardLayout { State = KeyboardState.LeftCtrl };
        using var view = new SurfaceController(ui.Enqueue, display, keyboardLayout: layout, pointerPlatform: platform);
        view.SetViewport(Panel);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b, TerminalInputMode.Vt));
        var events = new List<string>();
        sink.OnFocus = focused => events.Add(focused ? "gain" : "loss");
        view.IsWindowActive = view.HasFocus = true;
        Draw();
        TerminalPasteRequestedEventArgs? ticket = null;
        view.PasteRequested += (_, args) => { ticket = args; args.Handled = true; };
        view.KeyDown(new(Windows.System.VirtualKey.V, 0x2f));
        Assert.IsNotNull(ticket);
        Assert.IsTrue(view.PointerPressed(1, new(2, 8), false, () => { }, () => new PointerLease(() =>
        {
            events.Add("release");
            view.IsInputEnabled = true;
        })));
        view.IsInputEnabled = false;
        CollectionAssert.AreEqual(new[] { "gain", "release", "loss", "gain" }, events);
        Assert.IsFalse(ticket.TryPaste("stale"));
    }

    [TestMethod]
    public void DetachingDuringCaptureReleaseDiscardsPendingFocusLoss()
    {
        using var view = Create();
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b, TerminalInputMode.Vt));
        var focus = new List<bool>();
        sink.OnFocus = focus.Add;
        view.IsWindowActive = view.HasFocus = true;
        Draw();
        Assert.IsTrue(view.PointerPressed(1, new(2, 8), false, () => { },
            () => new PointerLease(sink.Binding.Dispose)));

        view.IsInputEnabled = false;
        Dispatch();
        Assert.AreEqual(TerminalPhase.Ended, view.State.Phase);
        CollectionAssert.AreEqual(new[] { true }, focus);
    }

    private void StartDrag(SurfaceController view)
    {
        Assert.IsTrue(Press(view, new(2, 40)));
        Assert.IsTrue(view.PointerUpdated(1, new(20, 0), leftButtonPressed: true));
        Assert.IsTrue(captured);
        Assert.IsNotNull(platform.Tick);
    }

    [TestMethod]
    [DataRow(Interruption.Hidden)]
    [DataRow(Interruption.Covered)]
    [DataRow(Interruption.Unloaded)]
    [DataRow(Interruption.Disposed)]
    [DataRow(Interruption.DeviceLost)]
    [DataRow(Interruption.Faulted)]
    [DataRow(Interruption.WorkerFault)]
    public void LosingEligibilityCancelsDragAndRejectsAllGestures(Interruption reason)
    {
        using var view = Create();
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b, TerminalInputMode.Vt));
        sink.Binding.Write(History);
        Draw();
        StartDrag(view);
        var selected = view.ReadSelectedText();
        Assert.AreNotEqual("", selected);
        var stale = platform.Tick!;
        switch (reason)
        {
            case Interruption.Hidden: view.IsHidden = true; break;
            case Interruption.Covered: view.IsInputEnabled = false; break;
            case Interruption.Unloaded: view.SetViewport(null); break;
            case Interruption.Disposed: view.Dispose(); break;
            case Interruption.DeviceLost:
                display.OnDispose = () =>
                {
                    var offset = view.State.Scrollbar.Offset;
                    stale();
                    Assert.AreEqual(offset, view.State.Scrollbar.Offset);
                    Assert.IsFalse(view.PointerUpdated(1, new(10, 10), leftButtonPressed: true));
                };
                display.Failures.Enqueue(NativeMethods.Status.DeviceLost);
                Draw();
                Assert.IsNull(view.PresentedState);
                break;
            case Interruption.Faulted:
            case Interruption.WorkerFault:
                sink.OnReply = () => throw new IOException();
                void Fail() => Assert.ThrowsExactly<IOException>(() => sink.Binding.Write("\x1b[6n"u8));
                if (reason == Interruption.Faulted) Fail();
                else
                {
                    Task.Run(Fail).GetAwaiter().GetResult();
                    Assert.IsTrue(captured); // Only the UI thread can release the lease.
                    Dispatch();
                }
                break;
        }
        Assert.IsFalse(captured);
        Assert.IsNull(platform.Tick);
        stale();
        Assert.IsFalse(view.PointerUpdated(1, new(1, 1), leftButtonPressed: true));
        Assert.IsFalse(view.PointerUpdated(1, new(1, 1), leftButtonPressed: false));
        Assert.IsFalse(view.PointerPressed(1, new(1, 1), false, () => Assert.Fail(), () => Capture(view)));
        Assert.IsFalse(view.PointerWheel(120));
        if (reason is not (Interruption.Disposed or Interruption.Faulted or Interruption.WorkerFault))
            Assert.AreEqual(selected, view.ReadSelectedText());
    }

    [TestMethod]
    public void PruningThePressCellReleasesCaptureOnDispatchWithoutAnotherMove()
    {
        using var view = Create();
        Assert.IsTrue(view.TrySetAppearance(new() { ScrollbackRows = 100 }));
        using var source = OpenHistory(view);
        StartDrag(view);
        var epoch = view.State.MappingEpoch;
        var output = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("more\r\n", 5000)));
        Task.Run(() => source.Write(output)).GetAwaiter().GetResult();
        Assert.AreNotEqual(epoch, view.State.MappingEpoch);
        Assert.IsTrue(captured);
        Dispatch();
        Assert.IsNull(platform.Tick);
        Assert.IsFalse(captured);
    }

    [TestMethod]
    [DataRow(false, "bcdef\nghij")]
    [DataRow(true, "bcd\nhij")]
    public void PanelDipsPreserveFractionalCellEdgesWithAsymmetricScales(bool alt, string expected)
    {
        using var view = Create();
        view.SetViewport(Panel with { ScaleX = 1.25f, ScaleY = 1.75f });
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write("abcdef\r\nghijkl\r\nmnopqr"u8);
        Draw();
        var (width, height) = view.State.CellSize;
        var start = PointerPosition.FromDips((width + 0.1) / 1.25, (height - 0.1) / 1.75, 1.25f, 1.75f);
        var end = PointerPosition.FromDips((4 * width - 0.1) / 1.25, (2 * height - 0.1) / 1.75, 1.25f, 1.75f);
        Assert.IsTrue(Press(view, start, alt));
        Assert.IsTrue(view.PointerUpdated(1, end, leftButtonPressed: true));
        Assert.IsTrue(view.PointerUpdated(1, end, leftButtonPressed: false));
        Assert.AreEqual(expected, view.ReadSelectedText());
        Draw();
        Assert.AreEqual(DefaultSelection, display.Pixels[width]);
        Assert.AreNotEqual(DefaultSelection, display.Pixels[0]);
    }

    [TestMethod]
    [DataRow(TerminalInputMode.Disabled, false)]
    [DataRow(TerminalInputMode.Vt, true)]
    public void LocalSelectionAndScrollDoNotRequireKeyboardOrLiveTransport(TerminalInputMode mode, bool end)
    {
        using var view = Create();
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b, mode));
        sink.Binding.Write(History);
        if (end) sink.Binding.Complete();
        Draw();
        Assert.IsFalse(view.TryPaste("ignored"));
        Assert.IsTrue(view.PointerWheel(120));
        Draw();
        Assert.AreEqual(end ? TerminalPhase.Ended : TerminalPhase.Live, view.PresentedState!.Value.Phase);
        Assert.IsFalse(view.State.Scrollbar.IsPinnedToBottom);
        var width = view.State.CellSize.WidthPx;
        var endPoint = new PointerPosition(4 * width - 0.1, 8);
        Assert.IsTrue(Press(view, new(width + 0.1, 8)));
        Assert.IsTrue(view.PointerUpdated(1, endPoint, leftButtonPressed: true));
        Assert.IsTrue(view.PointerUpdated(1, endPoint, leftButtonPressed: false));
        Assert.AreEqual("row", view.ReadSelectedText());
        view.ClearSelection();
        Assert.AreEqual("", view.ReadSelectedText());
    }

    [TestMethod]
    public void PressRequiresCommittedMappingAndOffsetButNotLatestOutput()
    {
        using var view = Create();
        using var source = view.OpenReadOnly();
        var point = new PointerPosition(2, 8);
        source.Write(History);
        Assert.IsFalse(Press(view, point));
        source.CommitInitialVt();
        Dispatch();
        Assert.IsFalse(Press(view, point));
        display.Tick();
        Assert.IsTrue(view.PointerWheel(120));
        Assert.IsFalse(Press(view, point));
        Draw();
        view.SetViewport(Panel with { WidthPx = Panel.WidthPx + 40 });
        Assert.AreEqual(view.State.Scrollbar.Offset, view.PresentedState!.Value.Scrollbar.Offset);
        Assert.IsFalse(Press(view, point));
        Draw();
        source.Write("!"u8);
        Assert.AreNotEqual(view.State.Revision, view.PresentedState!.Value.Revision);
        Assert.IsTrue(Press(view, point));
        Assert.IsTrue(view.PointerUpdated(1, point, leftButtonPressed: false));
        source.Write("\x1b[?2026h"u8);
        Assert.IsFalse(Press(view, point));
        Assert.IsFalse(captured);
    }

    [TestMethod]
    public void HeldWheelAndAutoscrollRevealTogetherOnlyAfterSuccessfulRecovery()
    {
        using var view = Create();
        using var source = OpenHistory(view);
        var original = display.Last.State;
        var pixels = display.Pixels;
        StartDrag(view);
        source.Write("\x1b[?2026h"u8);
        Assert.IsTrue(view.PointerWheel(120));
        platform.Tick!();
        Dispatch();
        var offset = original.Scrollbar.Offset - 4;
        Assert.AreEqual(offset, view.State.Scrollbar.Offset);
        Assert.IsNull(display.Pending);
        Assert.AreEqual(original, view.PresentedState);
        Assert.AreSame(pixels, display.Pixels);
        source.Write("\x1b[?2026l"u8);
        display.Failures.Enqueue(NativeMethods.Status.DeviceLost);
        Draw();
        Assert.IsNull(view.PresentedState);
        Assert.AreSame(pixels, display.Pixels);
        Assert.IsFalse(captured);
        Assert.IsNull(platform.Tick);
        display.AfterDraw = () => view.ScrollToBottom(); // The surface can advance before the commit callback.
        display.Tick();
        AssertCommittedTopRow(view, offset);
        Assert.IsTrue(display.Last.State.HasSelection);
        Assert.IsTrue(display.Pixels.Contains(DefaultSelection));
        Assert.IsTrue(view.State.Scrollbar.IsPinnedToBottom);
        Assert.IsFalse(Press(view, new(1, 10)));
    }

    [TestMethod]
    public void FailedCaptureCancelsClickAndOnlyTheOwnerMayChangeADrag()
    {
        using var view = Create();
        using var source = OpenHistory(view);
        var point = new PointerPosition(2, 40);
        Assert.IsFalse(view.PointerPressed(1, point, false, () => { }, () => null));
        Assert.IsFalse(view.PointerUpdated(1, new(2, 0), leftButtonPressed: true));
        Assert.IsNull(platform.Tick);
        platform.TimeNs += 10_000_000;
        Assert.IsTrue(Press(view, point));
        Assert.IsFalse(view.State.HasSelection);
        Assert.IsFalse(view.PointerPressed(2, point, false, () => Assert.Fail(), () => Capture(view)));
        Assert.IsFalse(view.PointerUpdated(2, new(20, 0), leftButtonPressed: true));
        Assert.IsFalse(view.PointerUpdated(2, point, leftButtonPressed: false));
        view.PointerCanceled(2);
        Assert.IsTrue(captured);
        Assert.IsNull(platform.Tick);
        Assert.IsTrue(view.PointerUpdated(1, new(20, 0), leftButtonPressed: true));
        Assert.IsNotNull(platform.Tick);
        view.PointerCanceled(1);
        Assert.IsFalse(captured);
        Assert.IsNull(platform.Tick);
    }

    [TestMethod]
    [DataRow(Interruption.Hidden)]
    [DataRow(Interruption.Covered)]
    [DataRow(Interruption.Disposed)]
    public void ReentrantFocusCannotCaptureAfterLosingEligibility(Interruption reason)
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        Draw();
        bool focused = false;
        void Focus()
        {
            focused = true;
            if (reason == Interruption.Hidden) view.IsHidden = true;
            if (reason == Interruption.Disposed) view.Dispose();
            if (reason == Interruption.Covered)
            {
                view.IsInputEnabled = false;
                view.IsInputEnabled = true;
            }
        }
        Assert.IsFalse(view.PointerPressed(1, new(2, 10), false, Focus, () => throw new AssertFailedException()));
        Assert.IsTrue(focused);
    }

    [TestMethod]
    public void BlockedProtocolReplyAndKeyboardFocusLossDoNotInterruptLocalPointerInput()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var view = Create();
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b, TerminalInputMode.Vt));
        view.IsWindowActive = view.HasFocus = true;
        sink.Binding.Write(History);
        Draw();
        sink.OnReply = () =>
        {
            entered.Set();
            Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(10)));
        };
        var write = Task.Run(() => sink.Binding.Write("\x1b[6n"u8));
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));
            var offset = view.State.Scrollbar.Offset;
            StartDrag(view);
            view.HasFocus = false;
            view.IsWindowActive = false;
            Assert.IsTrue(view.PointerWheel(120));
            platform.Tick!();
            Assert.AreEqual(offset - 4, view.State.Scrollbar.Offset);
            Assert.IsTrue(view.PointerUpdated(1, new(20, 0), leftButtonPressed: false));
            Assert.AreNotEqual("", view.ReadSelectedText());
            view.ClearSelection();
            Assert.IsFalse(view.State.HasSelection);
            Assert.IsFalse(write.IsCompleted);
        }
        finally
        {
            release.Set();
            write.GetAwaiter().GetResult();
        }
    }

    [TestMethod]
    public void SyncStopsAndRestartsAtScrollLimit()
    {
        using var view = Create();
        using var source = OpenHistory(view);
        StartDrag(view);
        view.ScrollToTop();
        Dispatch();
        Assert.IsNull(platform.Tick);
        Assert.IsTrue(captured);
        view.ScrollBy(1);
        Dispatch();
        Assert.IsNotNull(platform.Tick);
        platform.Tick();
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
        Assert.IsNull(platform.Tick);
    }

    [TestMethod]
    public void UiResetImmediatelyFreesCaptureForTheNextPressWithoutAPresenter()
    {
        using var view = new SurfaceController(ui.Enqueue, pointerPlatform: platform);
        view.SetViewport(Panel);
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write(History);
        StartDrag(view);
        var stale = platform.Tick!;
        source.Reset();
        Assert.IsFalse(captured);
        Assert.IsNull(platform.Tick);
        Assert.IsTrue(Press(view, new(2, 40)));
        stale();
        Assert.IsTrue(captured);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ResetRetiresAutoscrollOnTheUiThreadAndRequiresANewMapping(bool worker)
    {
        using var view = Create();
        using var source = OpenHistory(view);
        StartDrag(view);
        Dispatch(); // Already have a frame request when Reset changes the mapping.
        if (worker)
        {
            Task.Run(source.Reset).GetAwaiter().GetResult();
            Assert.IsTrue(captured);
            Dispatch();
        }
        else source.Reset();
        Assert.IsFalse(captured);
        Assert.IsNull(platform.Tick);
        Assert.AreNotEqual(view.PresentedState!.Value.MappingEpoch, view.State.MappingEpoch);
        Assert.IsFalse(Press(view, new(2, 40)));
        display.Tick();
        Assert.IsTrue(Press(view, new(2, 40)));
    }

    [TestMethod]
    public void CaptureExceptionCannotStrandPointerOwnership()
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        Draw();
        var point = new PointerPosition(2, 10);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            view.PointerPressed(1, point, false, () => { }, () => throw new InvalidOperationException()));
        Assert.IsTrue(Press(view, point));
        Assert.IsTrue(view.PointerUpdated(1, point, leftButtonPressed: false));
    }

    [TestMethod]
    public void PostingPointerChangesDoesNotBlockWorkerAccessToTheSurface()
    {
        Action? checkWorker = null;
        using var view = new SurfaceController(action =>
        {
            checkWorker?.Invoke();
            ui.Enqueue(action);
        }, display, pointerPlatform: platform);
        view.SetViewport(Panel);
        using var source = OpenHistory(view);
        checkWorker = () => Assert.IsTrue(Task.Run(() => view.State).Wait(TimeSpan.FromSeconds(3)));
        view.IsWindowActive = true;
        Assert.IsTrue(view.PointerPressed(1, new(2, 40), false, () => view.HasFocus = true, () => Capture(view)));
        Draw();
        Assert.IsTrue(view.PointerWheel(120));
        Draw();
        Assert.IsTrue(view.PointerUpdated(1, new(20, 0), leftButtonPressed: true));
        Draw();
        view.ClearSelection();
        Draw();
        view.ScrollBy(-1);
        Draw();
        view.ScrollToTop();
        Draw();
        source.Reset();
        checkWorker = null;
    }

    [TestMethod]
    [DataRow(TerminalStreamKind.VtRepaint, true)]
    [DataRow(TerminalStreamKind.VtRepaint, false)]
    [DataRow(TerminalStreamKind.Snapshot, false)]
    public void WithoutAPresenterOnlyACommittedStreamAllowsGestures(TerminalStreamKind kind, bool commit)
    {
        using var view = new SurfaceController(ui.Enqueue, pointerPlatform: platform);
        var point = new PointerPosition(2, 8);
        Assert.IsFalse(Press(view, point));
        using var source = view.OpenReadOnly(kind);
        Assert.IsFalse(Press(view, point));
        Assert.IsFalse(view.PointerWheel(120));
        if (commit) source.CommitInitialVt();
        if (kind == TerminalStreamKind.Snapshot) source.Dispose();
        else source.Complete();
        Assert.AreEqual(commit, view.PointerWheel(120));
        Assert.AreEqual(commit, Press(view, point));
        Assert.AreEqual(commit, captured);
    }

    [TestMethod]
    public void PressInPartialColumnFocusesWithoutCapturingOrClearingTheSelection()
    {
        using var view = Create();
        var width = view.State.CellSize.WidthPx;
        view.SetViewport(Panel with { WidthPx = 12 * width + 1 });
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write("hello"u8);
        Draw();
        Assert.IsTrue(Press(view, new(1, 8)));
        var end = new PointerPosition(5 * width - 0.1, 8);
        Assert.IsTrue(view.PointerUpdated(1, end, leftButtonPressed: true));
        Assert.IsTrue(view.PointerUpdated(1, end, leftButtonPressed: false));
        Assert.AreEqual("hello", view.ReadSelectedText());

        bool focused = false;
        Assert.IsFalse(view.PointerPressed(1, new(12 * width + 0.5, 8), false,
            () => focused = true, () => throw new AssertFailedException("Dead zone requested capture")));
        Assert.IsTrue(focused);
        Assert.AreEqual("hello", view.ReadSelectedText());
    }

    [TestMethod]
    public void WheelUsesWindowsLinesWithoutFocusAndCommitsHistoryWithItsPixels()
    {
        using var view = Create();
        using var source = view.OpenReadOnly();
        source.Write(History);
        Assert.IsFalse(view.PointerWheel(120));
        source.CommitInitialVt();
        Dispatch();
        Assert.IsFalse(view.PointerWheel(120));
        display.Tick();
        var before = display.Last.State;
        var pixels = display.Pixels;
        var offset = before.Scrollbar.Offset;
        platform.WheelLines = 0;
        Assert.IsFalse(view.PointerWheel(120));
        platform.WheelLines = 3;
        Assert.IsTrue(view.PointerWheel(20));
        Dispatch();
        Assert.IsNull(display.Pending);
        Assert.IsTrue(view.PointerWheel(20));
        Dispatch();
        Assert.AreEqual(offset - 1, view.State.Scrollbar.Offset);
        Assert.AreEqual(before, view.PresentedState);
        Assert.AreSame(pixels, display.Pixels);
        display.Tick();
        AssertCommittedTopRow(view, offset - 1);
        platform.WheelLines = uint.MaxValue;
        Assert.IsTrue(view.PointerWheel(120));
        Assert.AreEqual(offset - 1 - before.Scrollbar.VisibleRows, view.State.Scrollbar.Offset);
    }
}
