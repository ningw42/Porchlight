using System.Collections.Concurrent;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;
using static Porchlight.Terminal.WinUI.NativeMethods.PointerButtons;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public partial class TerminalPointerTests
{
    private enum DragEnd { Loss, Move, OtherRelease, Release }
    public enum CopyInterruption { Replace, Dispose, Hide, Cover, Unload, Reset, Detach }

    [TestMethod]
    public void CopyOnSelectionOnlyWritesOnGenuineLeftReleaseIncludingWordAndLine()
    {
        using var view = Create();
        using var source = view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write("hello world"u8);
        source.Complete();
        Draw();
        var writes = new List<string>();
        view.CopyOnSelection = true;
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        var point = new PointerPosition(1, 8);
        Click(view, point);
        Click(view, point);
        Click(view, point);
        CollectionAssert.AreEqual(new[] { "hello", "hello world" }, writes);
        Assert.AreEqual("hello world", view.ReadSelectedText());
        foreach (var finish in new[] { DragEnd.Loss, DragEnd.Move, DragEnd.OtherRelease, DragEnd.Release })
        {
            platform.TimeNs += 800_000_000;
            Assert.IsTrue(Press(view, point));
            var end = SelectionDrag.Extend(view);
            Assert.HasCount(2, writes);
            if (finish == DragEnd.Loss) view.PointerCanceled(1);
            else view.PointerUpdated(new(1, end, LeftReleased: finish == DragEnd.Release),
                isRelease: finish is DragEnd.OtherRelease or DragEnd.Release);
            Assert.IsFalse(captured);
        }
        Assert.IsFalse(view.PointerUpdated(new(1, point), isRelease: true));
        CollectionAssert.AreEqual(new[] { "hello", "hello world", "hello" }, writes);
        Assert.AreEqual("hello", view.ReadSelectedText());
    }

    [TestMethod]
    [DataRow(CopyInterruption.Replace)]
    [DataRow(CopyInterruption.Dispose)]
    [DataRow(CopyInterruption.Hide)]
    [DataRow(CopyInterruption.Cover)]
    [DataRow(CopyInterruption.Unload)]
    [DataRow(CopyInterruption.Reset)]
    [DataRow(CopyInterruption.Detach)]
    public void ReentrantCaptureReleaseCanRevokeAPendingCopy(CopyInterruption interruption)
    {
        using var view = Create();
        var sink = Reporting(view, "hello"u8);
        view.CopyOnSelection = true;
        void Write(object? sender, TerminalClipboardWriteRequestedEventArgs args) => Assert.Fail("Stale copy");
        view.ClipboardWriteRequested += Write;
        bool released = false;
        Assert.IsTrue(view.PointerPressed(new(1, new(1, 8), Left), () => { }, () => new PointerLease(() =>
        {
            released = true;
            switch (interruption)
            {
                case CopyInterruption.Dispose: view.Dispose(); break;
                case CopyInterruption.Reset: OnWorker(sink.Binding.Reset); break;
                case CopyInterruption.Detach: OnWorker(sink.Binding.Dispose); break;
                case CopyInterruption.Hide: view.IsHidden = true; view.IsHidden = false; Draw(); break;
                case CopyInterruption.Cover: view.IsInputEnabled = false; view.IsInputEnabled = true; break;
                case CopyInterruption.Unload: view.SetViewport(null); view.SetViewport(Panel); Draw(); break;
                case CopyInterruption.Replace:
                    view.ClipboardWriteRequested -= Write;
                    view.ClipboardWriteRequested += Write;
                    break;
            }
        })));
        var end = SelectionDrag.Extend(view);
        Assert.IsTrue(view.PointerUpdated(new(1, end, LeftReleased: true), isRelease: true));
        Assert.IsTrue(released);
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    public void NaturalEndDuringCaptureReleaseKeepsTheCompletedUserCopy()
    {
        using var view = Create();
        var sink = Reporting(view, "hello"u8);
        view.CopyOnSelection = true;
        var writes = new List<string>();
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        Assert.IsTrue(view.PointerPressed(new(1, new(1, 8), Left), () => { },
            () => new PointerLease(sink.Binding.Complete)));
        var end = SelectionDrag.Extend(view);
        Assert.IsTrue(view.PointerUpdated(new(1, end, LeftReleased: true), isRelease: true));
        Assert.AreEqual(TerminalPhase.Ended, view.State.Phase);
        Assert.AreEqual("hello", writes.Single());
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CompletedCopySurvivesReplacementPressDuringNotificationOrRelease(bool rightClick)
    {
        using var view = new SurfaceController(action => action(), display, pointerPlatform: platform);
        view.SetViewport(Panel);
        var sink = Reporting(view, "hello world"u8);
        var writes = new List<string>();
        view.CopyOnSelection = !rightClick;
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        var point = new PointerPosition(1, 8);
        void Replace()
        {
            Assert.IsTrue(Press(view, new(7 * view.State.CellSize.WidthPx, 8)));
            view.PointerCanceled(1); // Old capture loss must not cancel the replacement.
        }
        Assert.IsTrue(view.PointerPressed(new(1, point, Left), () => { }, () => new PointerLease(() =>
        {
            if (!rightClick) Replace();
        })));
        var end = SelectionDrag.Extend(view);
        view.PointerUpdated(new(1, end, LeftReleased: true), isRelease: true);
        if (rightClick)
        {
            void OnClear(object? sender, EventArgs args)
            {
                view.StateChanged -= OnClear;
                Assert.IsTrue(Press(view, point));
            }
            view.StateChanged += OnClear;
            Assert.IsTrue(view.PointerPressed(new(1, point, Right), () => { }, () => throw new AssertFailedException()));
        }
        Assert.IsTrue(captured);
        Assert.AreEqual("hello", writes.Single());
        Assert.IsEmpty(sink.Packets);
        view.PointerCanceled(1);
        Assert.IsFalse(captured);
    }

    private const uint DefaultSelection = 0xff264f78u;
    private readonly ConcurrentQueue<Action> ui = new();
    private readonly HeadlessPresentation display = new();
    private readonly FakePointerPlatform platform = new();
    private bool captured;
    private static readonly Viewport Panel = new(320, 120, 1, 1);
    private static readonly byte[] History = Encoding.UTF8.GetBytes(string.Join("\r\n",
        Enumerable.Range(0, 40).Select(i => $"\x1b[48;2;32;64;{i}m \x1b[0mrow {i:D2}")));

    private SurfaceController Create(IKeyboardLayout? keyboardLayout = null)
    {
        var view = new SurfaceController(ui.Enqueue, display, keyboardLayout: keyboardLayout, pointerPlatform: platform);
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

    // A synchronous wait on Task.Run can inline it on the test's UI thread.
    private static void OnWorker(Action action) => Task.Run(action).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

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
        => view.PointerPressed(new(1, point, Left, alt ? KeyModifiers.Alt : 0), () => { }, () => Capture(view));

    private static bool Wheel(SurfaceController view, int delta)
        => view.PointerWheel(new(1, new(2, 8)), delta, horizontal: false);

    private void Click(SurfaceController view, PointerPosition point)
    {
        platform.TimeNs += 100_000_000;
        Assert.IsTrue(Press(view, point));
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, point, LeftReleased: true), isRelease: true));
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
        Assert.IsTrue(view.PointerUpdated(new(1, end, Left), isRelease: false));
        Assert.IsTrue(view.PointerUpdated(new(1, end), isRelease: true));
        Assert.AreEqual("alpha\nalpha\nalpha", view.ReadSelectedText());
    }

    [TestMethod]
    public void DragTimerUsesLatestPointAndIgnoresQueuedTicksAcrossBandAndCaptureChanges()
    {
        using var view = Create();
        using var source = OpenHistory(view);
        view.CopyOnSelection = true;
        var writes = new List<string>();
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        var before = display.Last.State;
        var offset = before.Scrollbar.Offset;
        var pixels = display.Pixels;
        var inside = new PointerPosition(2, 40);
        Assert.IsTrue(Press(view, inside));
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), Left), isRelease: false));
        var slow = platform.Tick;
        Assert.IsNotNull(slow);
        var interval = platform.IntervalMs;
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, -90), Left), isRelease: false));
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
        Assert.IsTrue(view.PointerUpdated(new(1, inside, Left), isRelease: false));
        Assert.IsNull(platform.Tick);
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, -90), Left), isRelease: false));
        fast();
        Assert.AreEqual(offset - 1, view.State.Scrollbar.Offset);
        var stale = platform.Tick;
        Assert.IsNotNull(stale);
        view.PointerCanceled(1);
        Assert.IsNull(platform.Tick);
        Assert.IsFalse(captured);
        Assert.IsTrue(Press(view, inside));
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), Left), isRelease: false));
        stale();
        Assert.AreEqual(offset - 1, view.State.Scrollbar.Offset);
        Assert.IsEmpty(writes);
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), LeftReleased: true), isRelease: true));
        Assert.AreEqual(view.ReadSelectedText(), writes.Single());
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
        public Action? OnMeasure { get; set; }
        public Action? OnResize { get; set; }
        public void OnCellMeasured(TerminalCellSize size) => OnMeasure?.Invoke();
        public void OnGridResized(TerminalGridSize size) => OnResize?.Invoke();
        public Action<bool>? OnFocus { get; set; }
        public List<string> FocusReports { get; } = [];
        public void OnFocusChanged(bool focused, ReadOnlySpan<byte> report)
        {
            if (!report.IsEmpty) FocusReports.Add(Encoding.ASCII.GetString(report));
            OnFocus?.Invoke(focused);
        }
        public Action? OnPointer { get; set; }
        public List<string> Packets { get; } = [];
        public void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind)
        {
            Assert.AreEqual(TerminalUserInputKind.Pointer, kind);
            Packets.Add(Encoding.UTF8.GetString(bytes));
            OnPointer?.Invoke();
        }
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
        Assert.IsTrue(view.PointerPressed(new(1, new(2, 8), Left), () => { }, () => new PointerLease(() =>
        {
            events.Add("release");
            view.IsInputEnabled = true;
        })));
        view.IsInputEnabled = false;
        CollectionAssert.AreEqual(new[] { "gain", "release", "loss", "gain" }, events);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, ticket.TryPaste("stale").Status);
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
        Assert.IsTrue(view.PointerPressed(new(1, new(2, 8), Left), () => { },
            () => new PointerLease(sink.Binding.Dispose)));

        view.IsInputEnabled = false;
        Dispatch();
        Assert.AreEqual(TerminalPhase.Ended, view.State.Phase);
        CollectionAssert.AreEqual(new[] { true }, focus);
    }

    [TestMethod]
    public void SpecimenSeparatesMouseReportsFromKeyboardAndPaste()
    {
        using var view = Create();
        var specimen = view.Connect(TerminalStreamKind.Empty, (_, b) => new Specimen(b, TerminalInputMode.Vt));
        specimen.Binding.Write("\x1b[?1000;1006h"u8);
        Draw();
        specimen.SendUserInput("k"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("ab").Status);
        Assert.IsTrue(Wheel(view, 240));
        Assert.AreEqual(1, specimen.KeyboardBytes);
        Assert.AreEqual(2, specimen.PasteBytes);
        Assert.AreEqual(20, specimen.PointerBytes);
    }

    private static Specimen OpenMouseSpecimen(SurfaceController view)
    {
        var sample = view.Connect(TerminalStreamKind.Empty, (_, b) => new Specimen(b, TerminalInputMode.Vt));
        sample.Binding.Write(MouseSpecimen.Start(view.State.GridSize.Columns));
        return sample;
    }

    [TestMethod]
    public void PlaygroundMouseSampleReportsSgrAndKeepsShiftScrollLocal()
    {
        using var view = Create();
        var sample = OpenMouseSpecimen(view);
        Draw();
        Assert.AreEqual("SGR 1002 + 1006  Example site", view.ReadViewportRow(0));
        Assert.IsTrue(view.State.InputModes.HasFlag(TerminalInputModes.MouseTracking));
        Assert.AreEqual(0, sample.ReplyBytes);
        Click(view, new(2, 8));
        Assert.AreEqual("ESC[<0;1;1m", sample.LastPointerReport);
        Assert.AreEqual(18, sample.PointerBytes);
        sample.Binding.Write(MouseSpecimen.Hover);
        Draw();
        Assert.IsTrue(view.PointerUpdated(new(1, new(2, 8)), isRelease: false));
        Assert.AreEqual("ESC[<35;1;1M", sample.LastPointerReport);
        Assert.IsTrue(view.PointerWheel(new(1, new(2, 8), None, KeyModifiers.Shift), 120, horizontal: false));
        Draw();
        Assert.IsFalse(display.Last.State.Scrollbar.IsPinnedToBottom);
        Assert.AreEqual(28, sample.PointerBytes);
    }

    [TestMethod]
    public void PlaygroundAlternateScrollReportsBothCursorFormsAndCanBeDisabled()
    {
        using var view = Create();
        var sample = OpenMouseSpecimen(view);
        sample.Binding.Write(MouseSpecimen.Hover);
        sample.Binding.Write(MouseSpecimen.AlternateScroll);
        Draw();
        Assert.AreEqual("1007 normal", view.ReadViewportRow(0));
        Assert.IsFalse(view.State.InputModes.HasFlag(TerminalInputModes.MouseTracking));
        Assert.AreEqual(TerminalActiveScreen.Alternate, view.State.ActiveScreen);
        Assert.IsFalse(view.PointerWheel(new(1, new(2, 8), None, KeyModifiers.Ctrl), 120, horizontal: false));
        Assert.IsTrue(Wheel(view, 240));
        Assert.AreEqual("ESC[A", sample.LastPointerReport);
        sample.Binding.Write(MouseSpecimen.ApplicationScroll);
        Draw();
        Assert.AreEqual("1007 application", view.ReadViewportRow(0));
        Assert.IsTrue(view.State.InputModes.HasFlag(TerminalInputModes.ApplicationCursor));
        Assert.IsTrue(Wheel(view, -120));
        Assert.AreEqual("ESCOB", sample.LastPointerReport);
        sample.Binding.Write(MouseSpecimen.ScrollOff);
        Draw();
        Assert.AreEqual("1007 off", view.ReadViewportRow(0));
        Assert.IsFalse(Wheel(view, 120));
        Assert.AreEqual(9, sample.PointerBytes);
        Assert.AreEqual(0, sample.KeyboardBytes);
    }

    private Sink Reporting(SurfaceController view, ReadOnlySpan<byte> output)
    {
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b, TerminalInputMode.Vt));
        sink.Binding.Write(output);
        Draw();
        return sink;
    }

    [TestMethod]
    public void ChordTransitionsOnMovesUseLiveModifiersAndKeepCaptureUntilTheLastRelease()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1003;1006h"u8);
        var point = new PointerPosition(2, 8);
        Assert.IsTrue(Press(view, point));
        Assert.IsTrue(view.PointerUpdated(new(1, point, Left | Right, KeyModifiers.Shift), isRelease: false));
        Assert.IsTrue(view.PointerUpdated(new(1, point, Middle | X1 | X2), isRelease: false));
        view.PointerExited(1);
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
        Assert.IsFalse(captured);
        CollectionAssert.AreEqual(new[]
        {
            "\x1b[<0;1;1M", "\x1b[<6;1;1M", "\x1b[<0;1;1m\x1b[<2;1;1m\x1b[<1;1;1M\x1b[<128;1;1M\x1b[<129;1;1M",
            "\x1b[<1;1;1m\x1b[<128;1;1m\x1b[<129;1;1m"
        }, sink.Packets);
    }

    [TestMethod]
    public void ReentrantReplacementOnReleaseSurvivesOldCaptureLoss()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        var point = new PointerPosition(2, 8);
        int disposed = 0, released = 0;
        IDisposable Acquire()
        {
            // The platform has one capture per pointer, not per lease.
            var lease = view.CaptureLease(1, () => released++);
            return new PointerLease(() =>
            {
                disposed++;
                lease.Dispose();
                view.PointerCanceled(1);
            });
        }
        Assert.IsTrue(view.PointerPressed(new(1, point, Left), () => { }, Acquire));
        sink.OnPointer = () =>
        {
            sink.OnPointer = null;
            Assert.AreEqual(0, disposed);
            Assert.IsTrue(view.PointerPressed(new(1, point, Left), () => { }, Acquire));
        };
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
        Assert.AreEqual(1, disposed);
        Assert.AreEqual(0, released);
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
        Assert.AreEqual(2, disposed);
        Assert.AreEqual(1, released);
        CollectionAssert.AreEqual(new[] { "\x1b[<0;1;1M", "\x1b[<0;1;1m", "\x1b[<0;1;1M", "\x1b[<0;1;1m" }, sink.Packets);
    }

    [TestMethod]
    public void OnlyIdleMovesReportHoverAndExitResetsDeduplication()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1003;1006h"u8);
        PointerSample idle = new(1, new(2, 8));
        Assert.IsFalse(view.PointerUpdated(idle, isRelease: true));
        Assert.IsFalse(view.PointerUpdated(idle with { Buttons = Left }, isRelease: false));
        Assert.IsEmpty(sink.Packets);
        Assert.IsTrue(view.PointerUpdated(idle, isRelease: false));
        Assert.IsTrue(view.PointerUpdated(idle, isRelease: false));
        Assert.HasCount(1, sink.Packets);
        view.PointerExited(1);
        Assert.IsTrue(view.PointerUpdated(idle, isRelease: false));
        CollectionAssert.AreEqual(new[] { "\x1b[<35;1;1M", "\x1b[<35;1;1M" }, sink.Packets);
    }

    [TestMethod]
    public void FilteredExtendedButtonIsHandledWithoutFocusOrCapture()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000h"u8);
        Assert.IsTrue(view.PointerPressed(new(1, new(2, 8), X1), () => Assert.Fail(), () => throw new AssertFailedException()));
        Assert.IsEmpty(sink.Packets);
        Assert.IsTrue(Press(view, new(2, 8)));
        Assert.IsTrue(captured);
    }

    [TestMethod]
    public void HeldButtonsOnWheelDoNotChangeTheChordAndEachBurstIsOneRecord()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        var point = new PointerPosition(2, 8);
        Assert.IsTrue(Press(view, point));
        PointerSample wheel = new(1, point, Left | Right, KeyModifiers.Ctrl);
        Assert.IsTrue(view.PointerWheel(wheel, 240, horizontal: false));
        Assert.IsTrue(view.PointerWheel(wheel, 60, horizontal: true));
        Assert.IsTrue(view.PointerWheel(wheel, 60, horizontal: true));
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
        Assert.IsFalse(captured);
        CollectionAssert.AreEqual(new[]
        {
            "\x1b[<0;1;1M", "\x1b[<80;1;1M\x1b[<80;1;1M", "\x1b[<83;1;1M", "\x1b[<0;1;1m"
        }, sink.Packets);
    }

    [TestMethod]
    public void CtrlWheelBubblesWithoutEndingX10CaptureOrProducingAlternateScroll()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?9h"u8);
        var point = new PointerPosition(2, 8);
        Assert.IsTrue(Press(view, point));
        Assert.IsFalse(view.PointerWheel(new(1, point, Left, KeyModifiers.Ctrl), 120, horizontal: false));
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
        Assert.IsFalse(captured);
        sink.Binding.Write("\x1b[?9l\x1b[?1049;1007;1h"u8);
        Draw();
        Assert.IsFalse(view.PointerWheel(new(1, point, None, KeyModifiers.Ctrl), 120, horizontal: false));
        Assert.IsTrue(view.PointerWheel(new(1, point), -240, horizontal: false));
        CollectionAssert.AreEqual(new[] { "\x1b[M !!", "\x1bOB\x1bOB" }, sink.Packets);
    }

    [TestMethod]
    public void ShiftSelectionSurvivesWheelingIntoHistoryAndTrackingChanges()
    {
        using var view = Create();
        var sink = Reporting(view, History);
        sink.Binding.Write("\x1b[?1003;1006h"u8);
        var point = new PointerPosition(2, 40);
        Assert.IsTrue(view.PointerPressed(new(1, point, Left, KeyModifiers.Shift), () => { }, () => Capture(view)));
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), Left), isRelease: false));
        var tick = platform.Tick;
        Assert.IsNotNull(tick);
        Assert.IsFalse(view.PointerWheel(new(1, point, Left), 120, horizontal: true));
        Assert.AreSame(tick, platform.Tick);
        Assert.IsTrue(view.PointerWheel(new(1, point, Left, KeyModifiers.Ctrl), 120, horizontal: false));
        Assert.IsFalse(view.State.Scrollbar.IsPinnedToBottom);
        sink.Binding.Write("\x1b[?1003l\x1b[?1000h"u8);
        Draw();
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 8)), isRelease: true));
        Assert.IsFalse(captured);
        Assert.IsNull(platform.Tick);
        Assert.IsTrue(view.State.HasSelection);
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    public void FocusReportPrecedesPressAndLosingKeyboardFocusDuringCaptureDoesNotRetirePointerBytes()
    {
        using var view = Create();
        view.IsWindowActive = true;
        var sink = Reporting(view, "\x1b[?1000;1004;1006h"u8);
        Assert.IsTrue(view.PointerPressed(new(1, new(2, 8), Right), () => view.HasFocus = true, () =>
        {
            Assert.AreEqual("\x1b[I", sink.FocusReports.Single());
            Assert.IsEmpty(sink.Packets);
            view.HasFocus = false;
            return Capture(view);
        }));
        Assert.IsTrue(captured);
        Assert.AreEqual("\x1b[<2;1;1M", sink.Packets.Single());
        Assert.IsTrue(view.PointerUpdated(new(1, new(2, 8)), isRelease: true));
        Assert.AreEqual("\x1b[<2;1;1m", sink.Packets.Last());
    }

    public enum FocusChange { Resize, Scroll, Text }

    [TestMethod]
    [DataRow(FocusChange.Resize)]
    [DataRow(FocusChange.Scroll)]
    [DataRow(FocusChange.Text)]
    public void ClickThroughUsesPreFocusMappingAndOffsetButNotRevision(FocusChange change)
    {
        using var view = Create();
        var sink = Reporting(view, History);
        sink.Binding.Write("\x1b[?1000;1006h"u8);
        bool handled = view.PointerPressed(new(1, new(2, 8), Left), () =>
        {
            switch (change)
            {
                case FocusChange.Resize: view.SetViewport(Panel with { WidthPx = 400 }); break;
                case FocusChange.Scroll: view.ScrollToTop(); break;
                case FocusChange.Text: sink.Binding.Write("!"u8); break;
            }
            Draw();
        }, () => Capture(view));
        Assert.AreEqual(change == FocusChange.Text, handled);
        Assert.AreEqual(handled, captured);
        Assert.AreEqual(handled ? 1 : 0, sink.Packets.Count);
    }

    [TestMethod]
    public void HeldOrStaleCoordinatesCannotReportPressHoverOrWheel()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1003;1006h"u8);
        PointerSample idle = new(1, new(2, 8));
        void Reject()
        {
            Assert.IsFalse(Press(view, idle.Position));
            Assert.IsFalse(view.PointerUpdated(idle, isRelease: false));
            Assert.IsFalse(view.PointerWheel(idle, 120, horizontal: false));
            Assert.IsEmpty(sink.Packets);
        }
        sink.Binding.Write("\x1b[?2026h"u8);
        Reject();
        sink.Binding.Write("\x1b[?2026l"u8);
        view.SetViewport(Panel with { WidthPx = 400 });
        Reject();
        Draw();
        Assert.IsTrue(view.PointerUpdated(idle, isRelease: false));
        Assert.AreEqual("\x1b[<35;1;1M", sink.Packets.Single());
    }

    public enum CaptureChange { Reset, Detach, Hide, DisableTracking, WorkerReset, WorkerEof }

    [TestMethod]
    [DataRow(CaptureChange.Reset)]
    [DataRow(CaptureChange.Detach)]
    [DataRow(CaptureChange.Hide)]
    [DataRow(CaptureChange.DisableTracking)]
    [DataRow(CaptureChange.WorkerReset)]
    [DataRow(CaptureChange.WorkerEof)]
    public void InvalidatedCaptureDiscardsStagedPressAndDisposesUnadoptedLease(CaptureChange change)
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        int disposals = 0;
        Assert.IsFalse(view.PointerPressed(new(1, new(2, 8), Middle), () => { }, () =>
        {
            Assert.IsEmpty(sink.Packets);
            switch (change)
            {
                case CaptureChange.Reset: sink.Binding.Reset(); break;
                case CaptureChange.Detach: sink.Binding.Dispose(); break;
                case CaptureChange.Hide: view.IsHidden = true; break;
                case CaptureChange.DisableTracking: sink.Binding.Write("\x1b[?1000l"u8); break;
                case CaptureChange.WorkerReset: OnWorker(sink.Binding.Reset); break;
                case CaptureChange.WorkerEof: OnWorker(sink.Binding.Complete); break;
            }
            return new PointerLease(() => disposals++);
        }));
        Dispatch();
        Assert.AreEqual(1, disposals);
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    public void FailedDoubleClickCaptureStillPublishesSelectionAndRejectsRacingPress()
    {
        using var view = new SurfaceController(action => action(), display, pointerPlatform: platform);
        view.SetViewport(Panel);
        using var binding = view.OpenReadOnly(TerminalStreamKind.Empty);
        binding.Write("hello world\x1b[?1003h"u8);
        Draw();
        var point = new PointerPosition(2, 8);
        Click(view, point);
        bool published = false;
        view.StateChanged += (_, _) =>
        {
            if (published || !view.State.HasSelection) return;
            published = true;
            Assert.IsFalse(Press(view, point));
        };
        platform.TimeNs += 100_000_000;
        Assert.IsFalse(view.PointerPressed(new(1, point, Left), () => { }, () => null));
        Assert.IsTrue(published);
        Draw();
        Assert.IsTrue(view.PresentedState!.Value.HasSelection);
        Assert.AreEqual("hello", view.ReadSelectedText());
    }

    [TestMethod]
    public void StaleCaptureCleanupCannotCancelAReplacementPress()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        int disposals = 0;
        Assert.IsFalse(view.PointerPressed(new(1, new(2, 8), Right), () => { }, () =>
        {
            view.PointerCanceled(1);
            Assert.IsTrue(Press(view, new(2, 8)));
            return new PointerLease(() => { disposals++; view.PointerCanceled(1); });
        }));
        Assert.AreEqual(1, disposals);
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, new(2, 8)), isRelease: true));
        CollectionAssert.AreEqual(new[] { "\x1b[<0;1;1M", "\x1b[<0;1;1m" }, sink.Packets);
    }

    [TestMethod]
    public void ReleaseDetachesBeforeDeliveryAndDisposesAfterAThrowingSinkDisposesTheView()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        Assert.IsTrue(Press(view, new(2, 8)));
        sink.OnPointer = () =>
        {
            OnWorker(() => _ = view.State);
            view.Dispose();
            Assert.IsTrue(captured);
            throw new IOException();
        };
        Assert.ThrowsExactly<IOException>(() => view.PointerUpdated(new(1, new(2, 8)), isRelease: true));
        Assert.IsFalse(captured);
        Assert.AreEqual("\x1b[<0;1;1m", sink.Packets.Last());
    }

    [TestMethod]
    public void PointerFaultPublishesAndReleasesCaptureOutsideTheGate()
    {
        var writer = new NativeWriterFault();
        using var view = new SurfaceController(action => action(), display, measureViewport: writer.Measure, pointerPlatform: platform);
        view.SetViewport(Panel);
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        Assert.IsTrue(Press(view, new(2, 8)));
        int faults = 0;
        view.Faulted += (_, _) =>
        {
            OnWorker(() => _ = view.State);
            faults++;
        };
        writer.OverflowReplies();
        Assert.IsFalse(view.PointerUpdated(new(1, new(2, 8)), isRelease: true));
        Assert.AreEqual(1, faults);
        Assert.IsFalse(captured);
        Assert.HasCount(1, sink.Packets);
    }

    [TestMethod]
    public void ReleaseDuringAcquisitionRevokesTheStagedPress()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        var point = new PointerPosition(2, 8);
        Assert.IsFalse(view.PointerPressed(new(1, point, Left), () => { }, () =>
        {
            view.PointerUpdated(new(1, point), isRelease: true);
            return Capture(view);
        }));
        Assert.IsFalse(captured);
        Assert.IsEmpty(sink.Packets);
        Assert.IsTrue(Press(view, point));
    }

    [TestMethod]
    public void SynchronousSelectionClearCanSupersedePressBeforeCapture()
    {
        using var view = new SurfaceController(action => action(), display, pointerPlatform: platform);
        view.SetViewport(Panel);
        var sink = Reporting(view, "hello"u8);
        var point = new PointerPosition(2, 8);
        Click(view, point);
        Click(view, point);
        Assert.IsTrue(view.State.HasSelection);
        sink.Binding.Write("\x1b[?1000;1006h"u8);
        bool replaced = false;
        view.StateChanged += (_, _) =>
        {
            if (replaced || view.State.HasSelection) return;
            replaced = true;
            Assert.IsFalse(Press(view, point));
            view.PointerCanceled(1);
            Assert.IsTrue(Press(view, point));
        };
        Assert.IsFalse(view.PointerPressed(new(1, point, Right), () => { }, () => throw new AssertFailedException()));
        Assert.IsTrue(replaced);
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
        CollectionAssert.AreEqual(new[] { "\x1b[<0;1;1M", "\x1b[<0;1;1m" }, sink.Packets);
    }

    [TestMethod]
    public void LocalPressCanCommitAcrossEofDuringCapture()
    {
        using var view = Create();
        var sink = Reporting(view, "hello\x1b[?1000;1006h"u8);
        Assert.IsTrue(view.PointerPressed(new(1, new(1, 8), Left, KeyModifiers.Shift), () => { }, () =>
        {
            sink.Binding.Complete();
            return Capture(view);
        }));
        Dispatch();
        Assert.AreEqual(TerminalPhase.Ended, view.State.Phase);
        Assert.IsTrue(captured);
        var end = new PointerPosition(5 * view.State.CellSize.WidthPx - 0.1, 8);
        Assert.IsTrue(view.PointerUpdated(new(1, end, Left), isRelease: false));
        Assert.IsTrue(view.PointerUpdated(new(1, end), isRelease: true));
        Assert.AreEqual("hello", view.ReadSelectedText());
        Assert.IsEmpty(sink.Packets);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ClickThroughGainAndFocusLossPublishWriterFaultOutsideTheGate(bool loss)
    {
        var writer = new NativeWriterFault();
        using var view = new SurfaceController(action => action(), display, writer.Measure, pointerPlatform: platform)
            { IsWindowActive = true };
        view.SetViewport(Panel);
        var sink = Reporting(view, "\x1b[?1000;1004;1006h"u8);
        view.HasFocus = loss;
        int faults = 0;
        view.Faulted += (_, _) =>
        {
            OnWorker(() => _ = view.State);
            faults++;
        };
        writer.OverflowReplies();
        if (loss) view.HasFocus = false;
        else Assert.IsFalse(view.PointerPressed(new(1, new(2, 8), Left), () => view.HasFocus = true, () => Capture(view)));
        Assert.AreEqual(1, faults);
        Assert.IsEmpty(sink.Packets);
        Assert.IsFalse(captured);
    }

    [TestMethod]
    public void SynchronousStateChangeCannotSendPressBeforeFocusReport()
    {
        using var view = new SurfaceController(action => action(), display, pointerPlatform: platform)
            { IsWindowActive = true };
        view.SetViewport(Panel);
        var sink = Reporting(view, "\x1b[?1000;1004;1006h"u8);
        var order = new List<string>();
        sink.OnFocus = gained => { if (gained) order.Add(sink.FocusReports.Single()); };
        sink.OnPointer = () => order.Add(sink.Packets.Single());
        view.StateChanged += (_, _) =>
        {
            if (!view.HasFocus || captured) return;
            order.Add("state");
            Assert.IsTrue(Press(view, new(2, 8)));
        };
        view.HasFocus = true;
        CollectionAssert.AreEqual(new[] { "\x1b[I", "state", "\x1b[<0;1;1M" }, order);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReentrantLayoutPressPublishesRemainingLayoutAndFocusFirst(bool duringResize)
    {
        using var view = new SurfaceController(action => action(), pointerPlatform: platform)
            { IsHidden = true, IsWindowActive = true, HasFocus = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b, TerminalInputMode.Vt));
        view.SetViewport(Panel);
        sink.Binding.Write("\x1b[?1000;1004;1006h"u8);
        var order = new List<string>();
        sink.OnMeasure = () =>
        {
            order.Add("cell");
            if (!duringResize) Assert.IsTrue(Press(view, new(2, 8)));
        };
        sink.OnResize = () =>
        {
            order.Add("grid");
            if (duringResize) Assert.IsTrue(Press(view, new(2, 8)));
        };
        sink.OnFocus = gained => { if (gained) order.Add(sink.FocusReports.Single()); };
        sink.OnPointer = () => order.Add(sink.Packets.Single());
        view.IsHidden = false;
        CollectionAssert.AreEqual(new[] { "cell", "grid", "\x1b[I", "\x1b[<0;1;1M" }, order);
    }

    [TestMethod]
    public void RejectedOversizedWheelBurstLeavesActiveCaptureIntact()
    {
        using var view = Create();
        var sink = Reporting(view, "\x1b[?1000;1006h"u8);
        var point = new PointerPosition(2, 8);
        Assert.IsTrue(Press(view, point));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            view.PointerWheel(new(1, point, Left), 513 * 120, horizontal: false));
        Assert.IsTrue(captured);
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
        Assert.IsFalse(captured);
        CollectionAssert.AreEqual(new[] { "\x1b[<0;1;1M", "\x1b[<0;1;1m" }, sink.Packets);
    }

    private void StartDrag(SurfaceController view)
    {
        Assert.IsTrue(Press(view, new(2, 40)));
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), Left), isRelease: false));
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
                    Assert.IsFalse(view.PointerUpdated(new(1, new(10, 10), Left), isRelease: false));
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
                    OnWorker(Fail);
                    Assert.IsTrue(captured); // Only the UI thread can release the lease.
                    Dispatch();
                }
                break;
        }
        Assert.IsFalse(captured);
        Assert.IsNull(platform.Tick);
        stale();
        Assert.IsFalse(view.PointerUpdated(new(1, new(1, 1), Left), isRelease: false));
        Assert.IsFalse(view.PointerUpdated(new(1, new(1, 1)), isRelease: true));
        Assert.IsFalse(view.PointerPressed(new(1, new(1, 1), Left), () => Assert.Fail(), () => Capture(view)));
        Assert.IsFalse(Wheel(view, 120));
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
        OnWorker(() => source.Write(output));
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
        Assert.IsTrue(view.PointerUpdated(new(1, end, Left), isRelease: false));
        Assert.IsTrue(view.PointerUpdated(new(1, end), isRelease: true));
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
        sink.Binding.Write("\x1b[?1003;1006h"u8);
        if (end) sink.Binding.Complete();
        Draw();
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("ignored").Status);
        Assert.IsTrue(Wheel(view, 120));
        Draw();
        Assert.AreEqual(end ? TerminalPhase.Ended : TerminalPhase.Live, view.PresentedState!.Value.Phase);
        Assert.IsFalse(view.State.Scrollbar.IsPinnedToBottom);
        var width = view.State.CellSize.WidthPx;
        var endPoint = new PointerPosition(4 * width - 0.1, 8);
        Assert.IsTrue(Press(view, new(width + 0.1, 8)));
        Assert.IsTrue(view.PointerUpdated(new(1, endPoint, Left), isRelease: false));
        Assert.IsTrue(view.PointerUpdated(new(1, endPoint), isRelease: true));
        Assert.AreEqual("row", view.ReadSelectedText());
        Assert.IsEmpty(sink.Packets);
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
        Assert.IsTrue(Wheel(view, 120));
        Assert.IsFalse(Press(view, point));
        Draw();
        view.SetViewport(Panel with { WidthPx = Panel.WidthPx + 40 });
        Assert.AreEqual(view.State.Scrollbar.Offset, view.PresentedState!.Value.Scrollbar.Offset);
        Assert.IsFalse(Press(view, point));
        Draw();
        source.Write("!"u8);
        Assert.AreNotEqual(view.State.Revision, view.PresentedState!.Value.Revision);
        Assert.IsTrue(Press(view, point));
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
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
        Assert.IsTrue(Wheel(view, 120));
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
        Assert.IsFalse(view.PointerPressed(new(1, point, Left), () => { }, () => null));
        Assert.IsFalse(view.PointerUpdated(new(1, new(2, 0), Left), isRelease: false));
        Assert.IsNull(platform.Tick);
        platform.TimeNs += 10_000_000;
        Assert.IsTrue(Press(view, point));
        Assert.IsFalse(view.State.HasSelection);
        Assert.IsFalse(view.PointerPressed(new(2, point, Left), () => Assert.Fail(), () => Capture(view)));
        Assert.IsFalse(view.PointerUpdated(new(2, new(20, 0), Left), isRelease: false));
        Assert.IsFalse(view.PointerUpdated(new(2, point), isRelease: true));
        view.PointerCanceled(2);
        Assert.IsTrue(captured);
        Assert.IsNull(platform.Tick);
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), Left), isRelease: false));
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
        Assert.IsFalse(view.PointerPressed(new(1, new(2, 10), Left), Focus, () => throw new AssertFailedException()));
        Assert.IsTrue(focused);
    }

    [TestMethod]
    public void BlockedProtocolReplyAndKeyboardFocusLossDoNotInterruptPointerInput()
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
        var write = Task.Run(() => sink.Binding.Write("\x1b[?1000;1006h\x1b[6n"u8));
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.IsTrue(Press(view, new(2, 8)));
            Assert.IsTrue(view.PointerUpdated(new(1, new(2, 8)), isRelease: true));
            CollectionAssert.AreEqual(new[] { "\x1b[<0;1;1M", "\x1b[<0;1;1m" }, sink.Packets);
            var offset = view.State.Scrollbar.Offset;
            Assert.IsTrue(view.PointerPressed(new(1, new(2, 40), Left, KeyModifiers.Shift), () => { }, () => Capture(view)));
            Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), Left), isRelease: false));
            view.HasFocus = false;
            view.IsWindowActive = false;
            Assert.IsTrue(Wheel(view, 120));
            platform.Tick!();
            Assert.AreEqual(offset - 4, view.State.Scrollbar.Offset);
            Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0)), isRelease: true));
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
            OnWorker(source.Reset);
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
            view.PointerPressed(new(1, point, Left), () => { }, () => throw new InvalidOperationException()));
        Assert.IsTrue(Press(view, point));
        Assert.IsTrue(view.PointerUpdated(new(1, point), isRelease: true));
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
        checkWorker = () => OnWorker(() => _ = view.State);
        view.IsWindowActive = true;
        Assert.IsTrue(view.PointerPressed(new(1, new(2, 40), Left), () => view.HasFocus = true, () => Capture(view)));
        Draw();
        Assert.IsTrue(Wheel(view, 120));
        Draw();
        Assert.IsTrue(view.PointerUpdated(new(1, new(20, 0), Left), isRelease: false));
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
        Assert.IsFalse(Wheel(view, 120));
        if (commit) source.CommitInitialVt();
        if (kind == TerminalStreamKind.Snapshot) source.Dispose();
        else source.Complete();
        Assert.AreEqual(commit, Wheel(view, 120));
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
        Assert.IsTrue(view.PointerUpdated(new(1, end, Left), isRelease: false));
        Assert.IsTrue(view.PointerUpdated(new(1, end), isRelease: true));
        Assert.AreEqual("hello", view.ReadSelectedText());

        bool focused = false;
        Assert.IsFalse(view.PointerPressed(new(1, new(12 * width + 0.5, 8), Left),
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
        Assert.IsFalse(Wheel(view, 120));
        source.CommitInitialVt();
        Dispatch();
        Assert.IsFalse(Wheel(view, 120));
        display.Tick();
        var before = display.Last.State;
        var pixels = display.Pixels;
        var offset = before.Scrollbar.Offset;
        platform.WheelLines = 0;
        Assert.IsFalse(Wheel(view, 120));
        platform.WheelLines = 3;
        Assert.IsTrue(Wheel(view, 20));
        Dispatch();
        Assert.IsNull(display.Pending);
        Assert.IsTrue(Wheel(view, 20));
        Dispatch();
        Assert.AreEqual(offset - 1, view.State.Scrollbar.Offset);
        Assert.AreEqual(before, view.PresentedState);
        Assert.AreSame(pixels, display.Pixels);
        display.Tick();
        AssertCommittedTopRow(view, offset - 1);
        platform.WheelLines = uint.MaxValue;
        Assert.IsTrue(Wheel(view, 120));
        Assert.AreEqual(offset - 1 - before.Scrollbar.VisibleRows, view.State.Scrollbar.Offset);
    }
}
