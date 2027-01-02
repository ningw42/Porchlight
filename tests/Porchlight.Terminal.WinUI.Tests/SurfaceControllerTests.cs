using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;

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
    public void OnlyAnExplicitStartOrCommitCanRevealTheFirstFrame()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        Assert.AreEqual(0, display.ActiveLeases);
        Assert.IsNull(display.Pending);
        using var source = controller.OpenReadOnly();
        source.Write("first"u8);
        Dispatch();
        Assert.AreEqual(TerminalPhase.PrimingVt, controller.State.Phase);
        Assert.AreEqual(0, display.Requests);
        source.CommitInitialVt();
        Dispatch();
        display.Tick();
        Assert.AreEqual(TerminalPhase.Live, display.Last.State.Phase);
        Assert.ThrowsExactly<InvalidOperationException>(source.CommitInitialVt);
        source.Complete();
        Assert.AreEqual(TerminalPhase.Ended, controller.State.Phase);
    }

    [TestMethod]
    public unsafe void AppearanceCommitsAtomicallyAndMeasurementFailureLeavesStreamAndFrameAlive()
    {
        bool fail = false;
        NativeMethods.Status Measure(SurfaceHandle handle, in NativeMethods.Appearance value, out NativeMethods.LayoutResult result)
        {
            if (!fail) return NativeMethods.SetAppearance(handle, in value, out result);
            result = new() { GraphicsHR = unchecked((int)0x88985002) };
            return NativeMethods.Status.RenderFailed;
        }

        using var controller = new SurfaceController(ui.Enqueue, display, measureAppearance: Measure);
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        var failures = new List<TerminalPresentationFailedEventArgs>();
        controller.PresentationFailed += (_, e) => failures.Add(e);
        controller.Faulted += (_, _) => Assert.Fail("VT stream faulted");
        controller.SetViewport(new(320, 200, 1, 1));
        sink.Binding.Write("\x1b[41m "u8);
        Dispatch();
        display.Tick();
        var before = controller.State;
        var next = new TerminalAppearance
        {
            Font = new("Missing Porchlight Test Font", 22, 600),
            Palette = [.. Enumerable.Repeat(new TerminalRgb(12, 34, 56), 16)]
        };
        Assert.AreEqual(next, next with { Palette = [.. next.Palette] });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => controller.TrySetAppearance(next with { Palette = [new()] }));
        fail = true;
        Assert.IsFalse(controller.TrySetAppearance(next));
        Assert.AreEqual(unchecked((int)0x88985002), failures.Single().HResult);
        Assert.AreEqual(new TerminalAppearance(), controller.Appearance);
        Assert.AreEqual(before, controller.State);
        Assert.AreEqual(1, display.ActiveLeases);
        sink.Binding.Write("\x1b[6n"u8);
        Assert.AreEqual("\x1b[1;2R", sink.Replies);
        sink.Notifications.Clear();
        fail = false;
        Assert.IsTrue(controller.TrySetAppearance(next));
        Dispatch();
        display.Tick();
        Assert.AreEqual(0xff0c2238u, display.Pixels[0]);
        Assert.IsTrue(controller.State.UsedFontFallback);
        Assert.AreNotEqual(before.CellSize, controller.State.CellSize);
        CollectionAssert.AreEqual(new object[] { controller.State.CellSize, controller.State.GridSize }, sink.Notifications);
    }

    private const int UnicodeWidth = 960;
    private const uint DefaultBackground = 0xff0c0c0c;

    private uint[] UnicodeCell(int col, int row)
    {
        var size = display.Last.State.CellSize;
        int cw = (int)size.WidthPx, ch = (int)size.HeightPx;
        var pixels = new uint[cw * ch];
        for (int y = 0; y < ch; y++)
            Array.Copy(display.Pixels, (row * ch + y) * UnicodeWidth + col * cw, pixels, y * cw, cw);
        return pixels;
    }

    private TerminalState DrawUnicodeFrame(SurfaceController controller)
    {
        Dispatch();
        display.Tick();
        Assert.AreEqual(NativeMethods.FrameOutcome.Drawn, display.Last.Outcome);
        Assert.AreEqual(display.Last.State, controller.PresentedState);
        return display.Last.State;
    }

    [TestMethod]
    public void UnicodeCellsKeepTheirColumnsAndPresentationAcrossDpiAndFontChanges()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.SetViewport(new(UnicodeWidth, 400, 1, 1));
        Assert.IsTrue(controller.TrySetAppearance(new() { Font = new("Consolas", 20) }));
        using var source = controller.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write(Specimen.Unicode);

        TerminalCellSize CheckFrame()
        {
            var state = DrawUnicodeFrame(controller);
            Assert.IsFalse(state.UsedFontFallback, "Per-glyph fallback must not replace the requested family");
            var sentinel = UnicodeCell(6, 0);
            Assert.IsTrue(sentinel.Any(p => p != DefaultBackground));
            foreach (int row in new[] { 1, 2 })
            {
                CollectionAssert.AreEqual(sentinel, UnicodeCell(6, row), $"Shifted sentinel on row {row}");
                Assert.IsTrue(UnicodeCell(5, row).All(p => p == DefaultBackground));
            }
            foreach (int col in new[] { 1, 2, 3 })
                Assert.IsTrue(UnicodeCell(col, 1).Any(p => p != DefaultBackground), $"Missing CJK/kana ink in column {col}");
            Assert.IsTrue(UnicodeCell(4, 1).All(p => p == DefaultBackground), "Halfwidth kana bled into the next cell");
            var accented = UnicodeCell(9, 1);
            Assert.IsTrue(accented.Any(p => p != DefaultBackground));
            CollectionAssert.AreNotEqual(UnicodeCell(9, 0), accented, "Combining acute was dropped");
            Assert.IsTrue(UnicodeCell(10, 1).All(p => p == DefaultBackground));

            static System.Drawing.Color Rgb(uint pixel) => System.Drawing.Color.FromArgb(unchecked((int)pixel));
            const uint black = 0xff000000;
            var vs15 = UnicodeCell(1, 2);
            Assert.Contains(black, vs15, "Missing VS15 background");
            Assert.IsTrue(vs15.Any(p => Rgb(p).G > 64) && vs15.Select(Rgb).All(p => p.R == 0 && p.B == 0),
                "VS15 must use only green foreground ink on black");
            Assert.IsTrue(UnicodeCell(2, 2).All(p => p == DefaultBackground));
            foreach (int col in new[] { 3, 4 })
            {
                var vs16 = UnicodeCell(col, 2);
                Assert.Contains(black, vs16, $"Missing VS16 background in column {col}");
                Assert.IsTrue(vs16.Select(Rgb).Any(p => p.R > p.G + 64),
                    $"Missing intrinsic red VS16 ink in column {col}");
            }
            return state.CellSize;
        }

        var original = CheckFrame();
        controller.SetViewport(new(UnicodeWidth, 400, 1.25f, 1.5f));
        var scaled = CheckFrame();
        Assert.IsGreaterThan(original.HeightPx, scaled.HeightPx);
        Assert.IsTrue(controller.TrySetAppearance(new() { Font = new("Courier New", 26) }));
        Assert.AreNotEqual(scaled, CheckFrame());
    }

    [TestMethod]
    public void UnicodeBlockCursorReplaysTheSameWideGlyphFromEitherHalf()
    {
        using var controller = new SurfaceController(ui.Enqueue, display) { HasFocus = true, IsWindowActive = true };
        controller.SetViewport(new(UnicodeWidth, 320, 1, 1));
        using var source = controller.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write(Specimen.Unicode);
        var frame = DrawUnicodeFrame(controller);
        Assert.AreEqual(new TerminalCursor(2, 3, true, false), frame.Cursor);
        var tailFrame = display.Pixels;
        // The row below paints the same glyph in explicit cursor contrast colors.
        foreach (int col in new[] { 1, 2 })
        {
            var cursor = UnicodeCell(col, 3);
            Assert.Contains(0xffffffffu, cursor);
            Assert.IsTrue(cursor.Any(p => p != 0xffffffffu), $"No replayed ink in column {col}");
            CollectionAssert.AreEqual(UnicodeCell(col, 4), cursor);
        }
        foreach (int col in new[] { 0, 3 })
            Assert.IsTrue(UnicodeCell(col, 3).All(p => p == DefaultBackground));

        source.Write("\x1b[4;2H"u8);
        Assert.AreEqual(new TerminalCursor(1, 3, true, false), DrawUnicodeFrame(controller).Cursor);
        Assert.IsTrue(tailFrame.AsSpan().SequenceEqual(display.Pixels));
    }

    private const uint KittyRed = 0xffff0000, KittyBlue = 0xff0000ff;

    private uint[] DrawKittyMarkers(SurfaceController controller, ITerminalViewBinding stream)
    {
        stream.Write(KittySpecimen.Markers);
        Dispatch();
        display.Tick();
        Assert.AreEqual("BEFORE", controller.ReadViewportRow(0));
        Assert.AreEqual("AFTER", controller.ReadViewportRow(4));
        var state = display.Last.State;
        int rowLength = (int)(state.GridSize.Columns * state.CellSize.WidthPx * state.CellSize.HeightPx);
        foreach (int row in new[] { 0, 4 })
            Assert.IsTrue(display.Pixels.AsSpan(row * rowLength, rowLength).ContainsAnyExcept(DefaultBackground));
        return display.Pixels;
    }

    private void AssertKittyFrame(HeadlessPresentation target, uint[] markers, uint color)
    {
        Dispatch();
        target.Tick();
        Assert.AreEqual(NativeMethods.FrameOutcome.Drawn, target.Last.Outcome);
        var state = target.Last.State;
        Assert.AreEqual(new TerminalCursor(0, 1, false, false), state.Cursor);
        int width = state.GridSize.Columns * (int)state.CellSize.WidthPx, height = (int)state.CellSize.HeightPx;
        var expected = markers.ToArray();
        for (int y = height; y < 4 * height; y++)
            expected.AsSpan(y * width, 8 * (int)state.CellSize.WidthPx).Fill(color);
        Assert.IsTrue(target.Pixels.AsSpan().SequenceEqual(expected),
            $"Frame {target.Presents}: expected an 8 × 3 #{color:X8} patch and unchanged marker rows");
    }

    [TestMethod]
    public void KittyPngBetweenMarkersCanBeClearedRedrawnReplacedAndFreed()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.SetViewport(Grid(controller, 6, 12));
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        var markers = DrawKittyMarkers(controller, sink.Binding);
        void Check(ReadOnlySpan<byte> command, uint color)
        {
            sink.Binding.Write(command);
            AssertKittyFrame(display, markers, color);
        }

        Check(KittySpecimen.Red, KittyRed);
        Check(KittySpecimen.Clear, DefaultBackground);
        Check(KittySpecimen.Redraw, KittyRed);
        Check(KittySpecimen.Blue, KittyBlue);
        Check(KittySpecimen.Delete, DefaultBackground);
        Assert.AreEqual("", sink.Replies);
        Check(KittySpecimen.Redraw, DefaultBackground);
        StringAssert.Contains(sink.Replies, "i=1;ENOENT");
    }

    [TestMethod]
    public void KittyPngIdIsLocalToEachSurfaceEvenWhenReturningToAWarmView()
    {
        using var first = new SurfaceController(ui.Enqueue, display);
        var other = new HeadlessPresentation();
        using var second = new SurfaceController(ui.Enqueue, other);
        first.SetViewport(Grid(first, 6, 12));
        second.SetViewport(Grid(second, 6, 12));
        using var a = first.OpenReadOnly(TerminalStreamKind.Empty);
        using var b = second.OpenReadOnly(TerminalStreamKind.Empty);

        var markers = DrawKittyMarkers(first, a);
        a.Write(KittySpecimen.Red);
        AssertKittyFrame(display, markers, KittyRed);
        first.IsHidden = true;
        b.Write(KittySpecimen.Markers);
        b.Write(KittySpecimen.Redraw);
        AssertKittyFrame(other, markers, DefaultBackground);
        b.Write(KittySpecimen.Blue);
        AssertKittyFrame(other, markers, KittyBlue);
        first.IsHidden = false;
        AssertKittyFrame(display, markers, KittyRed);
        a.Write(KittySpecimen.Delete);
        AssertKittyFrame(display, markers, DefaultBackground);
        b.Write(KittySpecimen.Clear);
        b.Write(KittySpecimen.Redraw);
        AssertKittyFrame(other, markers, KittyBlue);
    }

    [TestMethod]
    public void CommittedStateBelongsToTheDrawEvenIfAWorkerWritesBeforePresentReturns()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        using var stream = controller.OpenReadOnly(TerminalStreamKind.Empty);
        controller.SetViewport(new(200, 100, 1, 1));
        var commits = new List<TerminalState?>();
        controller.FrameCommitted += (_, _) => commits.Add(controller.PresentedState);
        Dispatch();
        var drawn = controller.State;
        Assert.IsNull(controller.PresentedState);
        display.AfterDraw = () => Task.Run(() => stream.Write("next"u8))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        display.Tick();
        Assert.AreNotEqual(drawn, controller.State);
        Assert.AreEqual(drawn, commits.Single());
        Assert.AreEqual(drawn, controller.PresentedState);
        Assert.AreEqual(drawn.Revision, controller.PresentedTextBasis?.Revision);
        Assert.AreEqual((ushort)0, controller.PresentedTextBasis?.Column);
        display.AfterDraw = null;
        Dispatch();
        display.Tick();
        Assert.AreEqual(controller.State, commits[1]);
        Assert.AreEqual((ushort)4, controller.PresentedTextBasis?.Column);
        controller.IsHidden = true;
        Assert.IsNull(controller.PresentedState);
        Assert.IsNull(controller.PresentedTextBasis);
    }

    [TestMethod]
    public void HeldResizeAndFailedBindingNeverPublishNewTextGeometry()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        using var stream = controller.OpenReadOnly(TerminalStreamKind.Empty);
        var initial = new Viewport(400, 200, 1, 1);
        controller.SetViewport(initial);
        Dispatch();
        display.Tick();
        var drawn = controller.PresentedTextBasis;
        Assert.AreEqual(initial, drawn?.Viewport);
        stream.Write("\x1b[?2026h"u8);
        var resized = new Viewport(401, 200, 1, 1);
        controller.SetViewport(resized);
        Dispatch();
        Assert.IsNull(display.Pending);
        Assert.AreEqual(drawn, controller.PresentedTextBasis);
        stream.Write("\x1b[?2026l"u8);
        Dispatch();
        display.AfterDraw = () => display.Failures.Enqueue(NativeMethods.Status.DeviceLost);
        display.Tick();
        Assert.AreEqual(resized, display.Last.Text.Viewport);
        Assert.IsNull(controller.PresentedTextBasis);
        display.AfterDraw = null;
        display.Tick();
        Assert.AreEqual(resized, controller.PresentedTextBasis?.Viewport);
    }

    [TestMethod]
    public void ColdSnapshotRevealsOnlyTheReleasedAlternateThenPreservedPrimaryAndFirstHistoryRow()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        void Waiting()
        {
            Dispatch();
            Assert.AreEqual(0, display.ActiveLeases);
            Assert.AreEqual(0, display.Requests);
            Assert.IsEmpty(display.Frames);
            Assert.IsNull(controller.PresentedState);
        }

        // Compare glyphs as well as backgrounds to a known-good live rendering at
        // the same DPI. Reading emulator text alone would miss stale frame pixels.
        void AssertFirstCells(uint[] pixels, int columns, ReadOnlySpan<byte> expected)
        {
            var reference = new HeadlessPresentation();
            using var sample = new SurfaceController(ui.Enqueue, reference);
            sample.SetViewport(new(640, 320, 1.5f, 1.5f));
            sample.TrySetAppearance(new() { Font = new(SizeDip: 15) });
            using var source = sample.OpenReadOnly(TerminalStreamKind.Empty);
            source.Write(expected);
            Dispatch();
            reference.Tick();
            int width = columns * (int)sample.State.CellSize.WidthPx;
            for (int y = 0; y < sample.State.CellSize.HeightPx; y++)
                Assert.IsTrue(pixels.AsSpan(y * 640, width).SequenceEqual(reference.Pixels.AsSpan(y * 640, width)),
                    $"Unexpected first-row pixels at y={y}");
        }

        controller.SetViewport(Grid(controller, 12, 40));
        Waiting();
        var vt = new StringBuilder("\x1b[6n\x1b[48;2;11;22;33m");
        for (int i = 1; i <= 2100; i++)
            vt.Append($"{i:D4} {new string(' ', 78)}\r\n");
        vt.Append("\x1b[?1049h\x1b[?2026h\x1b[H\x1b[48;2;18;52;86m ALT\x1b[0m");
        var (bytes, ready) = TerminalSnapshot.FromVt(new(12, 40), 10000, Encoding.UTF8.GetBytes(vt.ToString()));
        var sink = controller.Connect(TerminalStreamKind.Snapshot, (_, b) => new Sink(b) { InputMode = TerminalInputMode.Disabled });
        var stream = sink.Binding;
        stream.Write(bytes.AsSpan(0, ready - 1));
        Assert.AreEqual(TerminalPhase.ReadingSnapshot, controller.State.Phase);
        Waiting();
        stream.Write(bytes.AsSpan(ready - 1, 1));
        Assert.AreEqual(TerminalPhase.Ready, controller.State.Phase);
        Assert.AreEqual(" ALT", controller.ReadViewportRow(0));
        Assert.IsTrue(controller.State.RenderHold);
        Assert.ThrowsExactly<InvalidOperationException>(controller.ScrollToTop);
        Waiting();
        int half = ready + (bytes.Length - ready) / 2;
        stream.Write(bytes.AsSpan(ready, half - ready));
        Assert.IsGreaterThan(0UL, controller.State.Restoration.RestoredPrimaryRows);
        Assert.AreEqual("", sink.Replies);
        controller.SetViewport(new(600, 300, 1.25f, 1.25f));
        Assert.IsTrue(controller.TrySetAppearance(new() { Font = new(SizeDip: 16) }));
        controller.IsWindowActive = controller.HasFocus = true;
        Waiting();
        stream.Write([.. bytes.AsSpan(half), .. " A B\x1b[6n"u8]);
        Assert.AreEqual(TerminalPhase.Live, controller.State.Phase);
        Assert.AreEqual((ulong)bytes.Length, controller.State.Restoration.SnapshotBytes);
        Assert.IsTrue(controller.State.RenderHold);
        Assert.AreEqual(" ALT A B", controller.ReadViewportRow(0));
        Assert.AreEqual("\x1b[1;9R", sink.Replies);
        Waiting();
        CollectionAssert.AreEqual(new object[] { controller.State.CellSize, controller.State.GridSize, (true, "") }, sink.Notifications);
        controller.SetViewport(new(640, 320, 1.5f, 1.5f));
        Assert.IsTrue(controller.TrySetAppearance(new() { Font = new(SizeDip: 15) }));
        Waiting();
        stream.Write("\x1b[?2026l"u8);
        Dispatch();
        display.Tick();
        var alt = display.Frames.Single();
        AssertFirstCells(alt.Pixels, 8, "\x1b[48;2;18;52;86m ALT\x1b[0m A B"u8);
        Assert.AreEqual(TerminalActiveScreen.Alternate, alt.State.ActiveScreen);
        Assert.AreEqual(0UL, alt.State.Scrollbar.Maximum);
        Assert.AreEqual(" ALT A B", controller.ReadViewportRow(0));
        Assert.AreEqual("\x1b[1;9R", sink.Replies);
        stream.Write("\x1b[?1049l"u8);
        Dispatch();
        display.Tick();
        var primary = display.Frames[1];
        Assert.AreEqual(TerminalActiveScreen.Primary, primary.State.ActiveScreen);
        Assert.IsGreaterThanOrEqualTo(2100UL, primary.State.Scrollbar.Maximum);
        Assert.IsTrue(primary.State.Scrollbar.IsPinnedToBottom);
        Assert.Contains(0xff0b1621u, primary.Pixels);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, controller.TryPaste("disabled").Status);
        display.Scroll(0);
        Dispatch();
        display.Tick();
        Assert.AreEqual(0UL, display.Frames[2].State.Scrollbar.Offset);
        Assert.StartsWith("0001", controller.ReadViewportRow(0));
        AssertFirstCells(display.Frames[2].Pixels, 4, "\x1b[48;2;11;22;33m0001"u8);
        Assert.HasCount(3, display.Frames);
        controller.ScrollBy(1);
        Assert.AreEqual(1UL, controller.State.Scrollbar.Offset);
        controller.ScrollBy(long.MaxValue);
        Assert.IsTrue(controller.State.Scrollbar.IsPinnedToBottom);
        controller.ScrollBy(long.MinValue);
        Assert.AreEqual(0UL, controller.State.Scrollbar.Offset);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task CancellingParkedRestoreDoesNotFaultOrWaitForMoreBytes(bool ready, bool disposeView)
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.Faulted += (_, _) => Assert.Fail("Cancellation is not a transport error");
        var (bytes, prefix) = TerminalSnapshot.FromVt(new(10, 30), 0, "ready"u8);
        var source = controller.OpenReadOnly(TerminalStreamKind.Snapshot);
        await Task.Run(() => source.Write(bytes.AsSpan(0, ready ? prefix : 1))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(ready ? TerminalPhase.Ready : TerminalPhase.ReadingSnapshot, controller.State.Phase);
        Dispatch();
        await Task.Run(() =>
        {
            if (disposeView) controller.Dispose();
            else source.Dispose();
        }).WaitAsync(TimeSpan.FromSeconds(5));
        source.Write(bytes);
        Dispatch();
        if (disposeView) Assert.ThrowsExactly<ObjectDisposedException>(() => _ = controller.State);
        else
        {
            Assert.AreEqual(TerminalPhase.Cancelled, controller.State.Phase);
            if (ready) Assert.AreEqual("ready", controller.ReadViewportRow(0));
        }
    }

    [TestMethod]
    public void ExplicitEofFaultsTruncatedSnapshotOnceWithoutPromotingItsCheckpoint()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.SetViewport(new(300, 200, 1, 1));
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        var source = controller.OpenReadOnly(TerminalStreamKind.Snapshot);
        var (bytes, ready) = TerminalSnapshot.FromVt(new(10, 30), 0, "checkpoint"u8);
        source.Write(bytes.AsSpan(0, ready));
        Assert.ThrowsExactly<InvalidOperationException>(source.Complete);
        Assert.ThrowsExactly<InvalidOperationException>(() => source.Write(bytes.AsSpan(ready)));
        Dispatch();
        Assert.AreEqual(1, faults);
        Assert.AreEqual("checkpoint", controller.ReadViewportRow(0));
        Assert.AreEqual(0, display.Requests);
    }

    [TestMethod]
    public void ConcurrentModeChangesNeverTruncateOrPadUserInput()
    {
        using var controller = new SurfaceController(ui.Enqueue, keyboardLayout: new FakeKeyboardLayout())
        {
            HasFocus = true, IsWindowActive = true
        };
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b) { InputMode = TerminalInputMode.Win32WhenRequested });
        var up = new KeyStroke(Windows.System.VirtualKey.Up, 72, true);
        var plus = new KeyStroke(Windows.System.VirtualKey.Add, 0x4e);
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                sink.Binding.Write("\x1b[?1004;2004;9001h"u8);
                started.Set();
                sink.Binding.Write("\x1b[?1004;2004;9001l\x1b[?66h"u8);
                sink.Binding.Write("\x1b[?66l"u8);
            }
        });
        try
        {
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
            for (int i = 0; i < 500; ++i)
            {
                controller.HasFocus = false;
                Assert.IsTrue(sink.Notifications[^1] is (false, "" or "\x1b[O"));
                controller.HasFocus = true;
                Assert.IsTrue(sink.Notifications[^1] is (true, "" or "\x1b[I"));
                sink.Input = "";
                controller.TryPaste("text");
                Assert.IsTrue(sink.Input is "text" or "\x1b[200~text\x1b[201~");
                sink.Input = "";
                controller.KeyDown(up);
                Assert.IsTrue(sink.Input is "\x1b[A" or "\x1b[38;72;0;1;256;1_");
                sink.Input = "";
                Assert.IsFalse(controller.KeyDown(plus));
                controller.CharacterReceived('+', 0x4e);
                Assert.IsTrue(sink.Input is "+" or "\x1bOk" or "\x1b[107;78;43;1;0;1_");
            }
        }
        finally
        {
            stop.Cancel();
            writer.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
    }

    [TestMethod]
    public void EofDoesNotCommitAPartialRepaintEvenAfterRelayout()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        using var source = controller.OpenReadOnly();
        source.Write("incomplete"u8);
        source.Complete();
        controller.SetViewport(new(320, 200, 1, 1));
        Dispatch();
        Assert.AreEqual(TerminalPhase.Ended, controller.State.Phase);
        Assert.AreEqual(0, display.Requests);
        Assert.AreEqual(0, display.ActiveLeases);
    }

    [TestMethod]
    public void ScrollGesturesRacingStreamRetirementAreIgnored()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.SetViewport(Grid(controller, 3, 20));
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("a\r\nb\r\nc\r\nd"u8);
        Dispatch();
        display.Tick();
        sink.OnReply = () => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => sink.Binding.Write("\x1b[6n"u8));
        display.Scroll(0);
        Dispatch();
        Assert.IsNull(controller.PresentedState);
    }

    [TestMethod]
    public void LayoutRacingAWorkerFaultRetiresOnlyTheStream()
    {
        ITerminalViewBinding? writer = null;
        NativeMethods.Status Measure(SurfaceHandle handle, in Viewport viewport, out NativeMethods.LayoutResult result)
        {
            if (writer is not null)
            {
                var flood = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
                Task.Run(() => Assert.ThrowsExactly<InvalidOperationException>(() => writer.Write(flood)))
                    .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            return NativeMethods.SetViewport(handle, in viewport, out result);
        }

        using var controller = new SurfaceController(ui.Enqueue, display, Measure);
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        controller.PresentationFailed += (_, _) => Assert.Fail("Not a graphics failure");
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.Tick();
        writer = sink.Binding;
        controller.SetViewport(new(300, 200, 2, 2));
        controller.HasFocus = controller.IsWindowActive = true;
        Dispatch();
        Assert.AreEqual(1, faults);
        Assert.AreEqual(0, display.ActiveLeases);
        Assert.IsNull(controller.PresentedState);
    }

    [TestMethod]
    public void UserInputDoesNotWaitForReplyDeliveryOrCallTheHostUnderLock()
    {
        var layout = new FakeKeyboardLayout();
        using var controller = new SurfaceController(ui.Enqueue, keyboardLayout: layout)
        {
            HasFocus = true, IsWindowActive = true
        };
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        sink.OnReply = () =>
        {
            entered.Set();
            Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(5)));
        };
        void ReadFromWorker() => Assert.IsTrue(Task.Run(() => controller.State).Wait(TimeSpan.FromSeconds(2)));
        sink.OnInput = ReadFromWorker;
        var thread = Environment.CurrentManagedThreadId;
        sink.OnFocus = () =>
        {
            Assert.AreEqual(thread, Environment.CurrentManagedThreadId);
            ReadFromWorker();
        };
        sink.Binding.Write("\x1b[?1004h"u8);
        controller.PasteRequested += (_, args) =>
        {
            ReadFromWorker();
            args.Handled = true;
            Assert.AreEqual(TerminalPasteStatus.Sent, args.TryPaste("a").Status);
        };
        var write = Task.Run(() => sink.Binding.Write("\x1b[6n"u8));
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
            controller.IsWindowActive = false;
            controller.IsWindowActive = true;
            CollectionAssert.AreEqual(new[] { "", "\x1b[O", "\x1b[I" }, sink.Reports);
            controller.KeyDown(new(Windows.System.VirtualKey.A, 0x1e));
            controller.CharacterReceived('a', 0x1e);
            layout.State = KeyboardState.LeftCtrl;
            controller.KeyDown(new(Windows.System.VirtualKey.V, 0x2f));
            Assert.AreEqual("aa", sink.Input);
        }
        finally
        {
            release.Set();
            write.GetAwaiter().GetResult();
        }
    }

    [TestMethod]
    public async Task DetachPreservesTheScreenWhenResetIsWaitingForDelivery()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        sink.OnReply = () =>
        {
            entered.Set();
            Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(5)));
        };
        var write = Task.Run(() => sink.Binding.Write("keep\x1b[6n"u8));
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
            var reset = StartWaitingDelivery(sink.Binding.Reset);
            sink.Binding.Dispose();
            await reset.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await write.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.AreEqual(TerminalPhase.Ended, controller.State.Phase);
        Assert.AreEqual("keep", controller.ReadViewportRow(0));
    }

    [TestMethod]
    public void DisposingDuringSnapshotNotificationStopsDispatch()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        controller.SetViewport(Grid(controller, 5, 20));
        var sink = controller.Connect(TerminalStreamKind.Snapshot, (_, b) => new Sink(b));
        Dispatch();
        sink.OnMeasure = controller.Dispose;
        controller.StateChanged += (_, _) => Assert.Fail("State is not readable after disposal");
        var snapshot = TerminalSnapshot.FromVt(new(5, 20), 20, "ready"u8);
        sink.Binding.Write(snapshot.Bytes);
        Dispatch();
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = controller.State);
        Assert.AreEqual(0, display.Requests);
    }

    [TestMethod]
    public void HidingDuringDeviceLossTeardownPreservesRetryForFreshLease()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        using var stream = controller.OpenReadOnly(TerminalStreamKind.Empty);
        controller.PresentationFailed += (_, _) => Assert.Fail("A fresh lease still has one device retry");
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.OnDispose = () => controller.IsHidden = true;
        display.Failures.Enqueue(NativeMethods.Status.DeviceLost);
        display.Tick();
        Assert.IsNull(display.Pending);
        display.OnDispose = null;
        controller.IsHidden = false;
        display.Failures.Enqueue(NativeMethods.Status.DeviceLost);
        display.Tick();
        display.Tick();
        Assert.IsTrue(display.Forced);
        Assert.AreEqual(controller.State, controller.PresentedState);
    }

    [TestMethod]
    public void SnapshotWithZeroScrollbackRetainsOnlyVisibleRows()
    {
        var grid = new TerminalGridSize(2, 20);
        var snapshot = TerminalSnapshot.FromVt(grid, 0, "older\r\nold\r\nfirst\r\nlast"u8);
        using var controller = new SurfaceController(ui.Enqueue);
        using var source = controller.OpenReadOnly(TerminalStreamKind.Snapshot);
        source.Write(snapshot.Bytes);
        controller.ScrollToTop();
        Assert.AreEqual(0UL, controller.State.Scrollbar.Maximum);
        Assert.AreEqual(0UL, controller.State.Restoration.RestoredPrimaryRows);
        Assert.AreEqual("first", controller.ReadViewportRow(0));
        Assert.AreEqual("last", controller.ReadViewportRow(1));
    }

    [TestMethod]
    public void BurstsCoalesceToOneCommittedFrameWithPhysicalPixelsAndFocus()
    {
        using var controller = new SurfaceController(ui.Enqueue, display);
        using var source = controller.OpenReadOnly(TerminalStreamKind.Empty);
        controller.SetViewport(new(200, 100, 1, 1));
        source.Write("\x1b[?1004h\x1b[48;2;18;52;86m "u8);
        Dispatch();
        source.Write(" \x1b[0m"u8);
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Viewport bounds = new(200, 100, 1, 1);
        Assert.AreEqual(0, display.ActiveLeases);
        controller.SetViewport(bounds);
        Dispatch();
        display.Tick();
        foreach (var stop in new Action[] { () => controller.IsHidden = true, () => controller.SetViewport(null),
            () => controller.SetViewport(new(0, 100, 1, 1)), () => controller.SetViewport(new(200, 0, 1, 1)) })
        {
            sink.Binding.Write("\rX"u8);
            Dispatch();
            var stale = display.Pending!;
            int draws = display.Presents;
            stop();
            Assert.AreEqual(0, display.ActiveLeases);
            Assert.IsNull(display.Pending);
            sink.Replies = "";
            sink.Binding.Write("Y\x1b[6n"u8);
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
        sink.Binding.Write("pending"u8);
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
        using var source = controller.OpenReadOnly(TerminalStreamKind.Empty);
        int changes = 0;
        controller.StateChanged += (_, _) => changes++;
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.Tick();
        source.Write("before"u8);
        Dispatch();
        var stale = display.Pending!;
        source.Write("\x1b[?2026h"u8);
        source.Write(" held"u8);
        Dispatch();
        Assert.AreEqual(3, changes);
        Assert.IsTrue(controller.State.RenderHold);
        Assert.AreEqual("before held", controller.ReadViewportRow(0));
        Assert.IsNull(display.Pending);
        stale();
        controller.SetViewport(new(210, 110, 1, 1));
        controller.IsHidden = true;
        controller.IsHidden = false;
        source.Write("!"u8);
        Dispatch();
        Assert.AreEqual(4, changes);
        Assert.AreEqual(2, display.Requests);
        Assert.AreEqual(1, display.Presents);
        Assert.IsNull(display.Pending);
        source.Write("\x1b[?2026l"u8);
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.OnPresent = display.OnDispose = () => Task.Run(() => sink.Binding.Write("x\x1b[6n"u8))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        display.Tick();
        Assert.AreEqual("\x1b[1;2R", sink.Replies);
        Dispatch(); // The write inside Present was already included in its draw.
        Assert.IsNull(display.Pending);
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        var failures = new List<TerminalPresentationFailedEventArgs>();
        controller.PresentationFailed += (_, e) => failures.Add(e);
        controller.Faulted += (_, _) => Assert.Fail("VT stream faulted");
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        display.Tick();
        display.Failures.Enqueue(lost ? NativeMethods.Status.DeviceLost : NativeMethods.Status.RenderFailed);
        sink.Binding.Write("X"u8);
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
        sink.Binding.Write("Y\x1b[6n"u8);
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        controller.SetViewport(new(200, 100, 1, 1));
        sink.OnReply = () => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => sink.Binding.Write("\x1b[6n"u8));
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        controller.PresentationFailed += (_, _) => Assert.Fail("A stream fault is not a graphics failure.");
        controller.SetViewport(new(200, 100, 1, 1));
        Dispatch();
        var flood = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
        display.OnPresent = () => Task.Run(() =>
            Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.Write(flood)))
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        controller.IsHidden = false;
        Assert.IsEmpty(sink.Notifications);
        Assert.AreEqual(0, display.ActiveLeases);
        controller.SetViewport(new(1, 1, 2, 2));
        var cell = controller.State.CellSize;
        CollectionAssert.AreEqual(new object[] { cell, new TerminalGridSize(1, 1), (true, "") }, sink.Notifications);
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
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
        sink.Binding.Write("X\x1b[6n"u8);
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
        var sinks = panes.Select(pane => pane.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b))).ToArray();
        Viewport bounds = new(200, 100, 1, 1);
        foreach (var pane in panes) pane.SetViewport(bounds);
        using var fixture = backstage.OpenReadOnly(TerminalStreamKind.Empty);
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
            sinks[i].Binding.Write("warm\x1b[6n"u8);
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
        using var source = controller.OpenReadOnly(TerminalStreamKind.Empty);
        Assert.AreEqual(new TerminalGridSize(30, 80), controller.State.GridSize);
        int changes = 0;
        controller.StateChanged += (_, _) => changes++;
        source.Write("\x1b[2;1H"u8);
        source.Write("字\x1b[6n"u8);
        Assert.AreEqual("字", controller.ReadViewportRow(1));
        Assert.AreEqual(new TerminalCursor(2, 1, true, false), controller.State.Cursor);
        Assert.AreEqual(0, changes);
        ui.Dequeue()();
        Assert.AreEqual(1, changes);
        Assert.IsEmpty(ui);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b)));
        source.Reset();
        Assert.AreEqual("", controller.ReadViewportRow(1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => controller.ReadViewportRow(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalGridSize(0, 10));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalGridSize(10, 65536));
    }

    private sealed class Sink(ITerminalViewBinding binding) : ITerminalByteSink
    {
        public TerminalInputMode InputMode { get; init; } = TerminalInputMode.Vt;
        public ITerminalViewBinding Binding => binding;
        public string Replies = "";
        public string Input = "";
        public List<object> Notifications { get; } = [];
        public IEnumerable<TerminalGridSize> Grids => Notifications.OfType<TerminalGridSize>();
        private IEnumerable<(bool Focused, string Report)> Edges => Notifications.OfType<(bool, string)>();
        public bool[] Focus => Edges.Select(edge => edge.Focused).ToArray();
        public string[] Reports => Edges.Select(edge => edge.Report).ToArray();
        public Action? OnFocus, OnBlur, OnResize, OnMeasure;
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
        public void OnFocusChanged(bool focused, ReadOnlySpan<byte> report)
        {
            Notifications.Add((focused, Encoding.ASCII.GetString(report)));
            (focused ? OnFocus : OnBlur)?.Invoke();
        }
        public int ReplyThread, ReplyCalls;
        public Action? OnReply, OnInput;

        public void SendProtocolReply(ReadOnlySpan<byte> bytes)
        {
            ReplyCalls++;
            Replies += Encoding.UTF8.GetString(bytes);
            ReplyThread = Environment.CurrentManagedThreadId;
            OnReply?.Invoke();
        }

        public void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind)
        {
            Input += Encoding.UTF8.GetString(bytes);
            OnInput?.Invoke();
        }
    }

    private static Task<int> StartWaitingWriter(ITerminalViewBinding binding, byte[] bytes) =>
        StartWaitingDelivery(() => binding.Write(bytes));

    private static Task<int> StartWaitingDelivery(Action deliver)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                deliver();
                done.SetResult(Environment.CurrentManagedThreadId);
            }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.Start();
        // Observe the worker waiting for the stream, not just scheduled to run.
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
    public void ConnectCannotPublishFocusFromAWorker()
    {
        using var view = new SurfaceController(ui.Enqueue) { HasFocus = true, IsWindowActive = true };
        Task.Factory.StartNew(() => Assert.ThrowsExactly<InvalidOperationException>(() =>
            view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b))), TaskCreationOptions.LongRunning)
            .GetAwaiter().GetResult();
        Assert.AreEqual(TerminalPhase.Unopened, view.State.Phase);
    }

    [TestMethod]
    public async Task ConnectPublishesBeforeEarlyWorkerCanDeliverReplies()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var grid = new TerminalGridSize(20, 40);
        controller.SetViewport(Grid(controller, 20, 40));
        Task<int>? worker = null;
        var sink = controller.Connect(TerminalStreamKind.Empty, (state, binding) =>
        {
            Assert.AreEqual(grid, state.GridSize);
            worker = StartWaitingWriter(binding, Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 100))));
            return new Sink(binding);
        });
        var thread = await worker!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(thread, sink.ReplyThread);
        Assert.AreEqual(1, sink.ReplyCalls);
        Assert.AreEqual(string.Concat(Enumerable.Repeat("\x1b[1;1R", 100)), sink.Replies);
        Assert.AreEqual("", sink.Input);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.OpenReadOnly());
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b)));
    }

    [TestMethod]
    public async Task FailedFactoryWakesWorkersAndFaultsOnlyOnce()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        Task? worker = null;
        Assert.ThrowsExactly<IOException>(() => controller.Connect<Sink>(TerminalStreamKind.Empty, (_, binding) =>
        {
            worker = StartWaitingWriter(binding, "\x1b[6n"u8.ToArray());
            throw new IOException();
        }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0, faults);
        Dispatch();
        Assert.AreEqual(1, faults);
        Assert.IsEmpty(ui);
    }

    [TestMethod]
    public void ReentryIsRejectedAndSinkFailureIsTerminal()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.OnReply = () => Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.Write("x"u8));
        sink.Binding.Write("\x1b[6n"u8);
        sink.OnReply = () => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => sink.Binding.Write("x\x1b[6n"u8));
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.Write("x"u8));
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        var flood = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.Write(flood));
        Assert.ThrowsExactly<InvalidOperationException>(sink.Binding.Reset);
        var retired = controller.State;
        controller.SetViewport(new(320, 200, 1, 1));
        Assert.AreEqual(retired, controller.State);
        controller.TryPaste("suppressed");
        controller.IsWindowActive = true;
        controller.HasFocus = true;
        Assert.AreEqual("", sink.Input);
        Assert.IsEmpty(sink.Focus);
        Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.Write("x"u8));
        while (ui.TryDequeue(out var callback)) callback();
        Assert.AreEqual(1, faults);
        Assert.AreEqual("", sink.Replies);
    }

    [TestMethod]
    public void DetachLeavesStateReadableButDisposalEndsViewOperations()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("before"u8);
        controller.HasFocus = controller.IsWindowActive = true;
        sink.Binding.Dispose();
        sink.Binding.Reset();
        sink.Binding.Write("after"u8);
        Assert.AreEqual("before", controller.ReadViewportRow(0));
        controller.Dispose();
        controller.HasFocus = false; // XAML can deliver LostFocus and Unloaded after closing a focused shell.
        controller.IsWindowActive = false;
        CollectionAssert.AreEqual(new[] { true }, sink.Focus);
        sink.Binding.Reset();
        sink.Binding.Write("after"u8);
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.OpenReadOnly());
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b)));
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.SetViewport(new(1, 1, 1, 1)));
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.ReadViewportRow(0));
    }

    [TestMethod]
    public async Task ConcurrentDisposeLetsTrailingOutputFinishSafely()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        using var entered = new ManualResetEventSlim();
        var worker = Task.Run(() =>
        {
            sink.Binding.Write("first"u8);
            entered.Set();
            for (int i = 0; i < 5000; ++i) sink.Binding.Write("more"u8);
            sink.Binding.Reset();
        });
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
        controller.Dispose();
        await worker.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public void FocusReportsTravelWithRealEdgesOnlyAndNeverScroll()
    {
        using var controller = new SurfaceController(ui.Enqueue) { IsWindowActive = true, HasFocus = true };
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        controller.SetViewport(Grid(controller, 2, 20));
        sink.Binding.Write("a\r\nb\r\nc\x1b[?1004h\x1b[?1004h"u8);
        controller.ScrollToTop();
        Dispatch();
        Assert.IsGreaterThan(0UL, controller.State.Scrollbar.Maximum);
        controller.IsInputEnabled = false;
        controller.HasFocus = false;
        controller.IsInputEnabled = true;
        controller.HasFocus = true;
        sink.Binding.Write("\x1b[?1004l"u8);
        controller.HasFocus = false;
        Dispatch();
        CollectionAssert.AreEqual(new[] { true, false, true, false }, sink.Focus);
        CollectionAssert.AreEqual(new[] { "", "\x1b[O", "\x1b[I", "" }, sink.Reports);
        Assert.AreEqual(0UL, controller.State.Scrollbar.Offset);
        Assert.AreEqual("", sink.Input + sink.Replies);
    }

    private void AssertBlockCursor(SurfaceController view, bool focused)
    {
        Dispatch();
        display.Tick();
        var state = view.State;
        int start = (int)state.CellSize.HeightPx * state.Cursor.Row * 200;
        Assert.AreEqual(0xffffffffu, display.Pixels[start]);
        Assert.AreEqual(focused ? 0xffffffffu : 0xff0c0c0cu, display.Pixels[start + 3 * 200 + 3]);
    }

    [TestMethod]
    public void EveryFocusLossReportsOnceAndRestoresTheSolidCursor()
    {
        Viewport bounds = new(200, 100, 1, 1);
        NativeMethods.Status Measure(SurfaceHandle handle, in Viewport value, out NativeMethods.LayoutResult result)
        {
            if (value == bounds) return NativeMethods.SetViewport(handle, in value, out result);
            result = new() { GraphicsHR = unchecked((int)0x88985002) };
            return NativeMethods.Status.RenderFailed;
        }
        using var view = new SurfaceController(ui.Enqueue, display, Measure, keyboardLayout: new FakeKeyboardLayout())
            { IsWindowActive = true, HasFocus = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("\x1b[?1004h"u8);
        view.SetViewport(bounds);
        sink.Binding.Write(Encoding.ASCII.GetBytes(new string('\n', 20)));
        Assert.IsGreaterThan(0UL, view.State.Scrollbar.Maximum);
        AssertBlockCursor(view, focused: true);
        CollectionAssert.AreEqual(new[] { "\x1b[I" }, sink.Reports);
        void Lose(Action lose, Action regain)
        {
            sink.Notifications.Clear();
            var key = new KeyStroke(Windows.System.VirtualKey.A, 0x1e);
            view.KeyDown(key);
            view.ScrollToTop();
            lose();
            Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
            CollectionAssert.AreEqual(new[] { false }, sink.Focus);
            CollectionAssert.AreEqual(new[] { "\x1b[O" }, sink.Reports);
            if (display.ActiveLeases != 0)
            {
                view.ScrollToBottom();
                AssertBlockCursor(view, focused: false);
                view.ScrollToTop();
            }
            regain();
            Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
            view.ScrollToBottom();
            AssertBlockCursor(view, focused: true);
            CollectionAssert.AreEqual(new[] { false, true }, sink.Focus);
            CollectionAssert.AreEqual(new[] { "\x1b[O", "\x1b[I" }, sink.Reports);
            view.CharacterReceived('a', 0x1e);
            Assert.IsFalse(view.KeyUp(key));
            Assert.AreEqual("", sink.Input);
        }
        Lose(() => view.IsHidden = true, () => view.IsHidden = false);
        Lose(() => view.IsInputEnabled = false, () => view.IsInputEnabled = true);
        Lose(() => view.SetViewport(null), () => view.SetViewport(bounds));
        Lose(() => view.SetViewport(new(300, 200, 1, 1)), () => view.SetViewport(bounds));
        Lose(() => view.IsWindowActive = false, () => view.IsWindowActive = true);
        Lose(() => view.HasFocus = false, () => view.HasFocus = true);
    }

    [TestMethod]
    public void OnlyLiveInteractiveEdgesCarryReportsEvenAcrossResetAndFault()
    {
        using var view = new SurfaceController(ui.Enqueue) { IsWindowActive = true };
        Assert.AreEqual(TerminalPhase.Unopened, view.State.Phase);
        view.HasFocus = true;
        var sink = view.Connect(TerminalStreamKind.VtRepaint, (_, b) => new Sink(b));
        sink.Binding.Write("\x1b[?1004h"u8);
        Assert.AreEqual(TerminalPhase.PrimingVt, view.State.Phase);
        view.HasFocus = false;
        view.HasFocus = true;
        sink.Binding.CommitInitialVt();
        Dispatch();
        CollectionAssert.AreEqual(new[] { "", "", "" }, sink.Reports);
        view.HasFocus = false;
        sink.Binding.Complete();
        Assert.AreEqual(TerminalPhase.Ended, view.State.Phase);
        view.HasFocus = true;
        view.HasFocus = false;
        sink.Binding.Reset();
        sink.Binding.Write("\x1b[?1004h"u8);
        view.HasFocus = true;
        sink.OnReply = () => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => sink.Binding.Write("\x1b[6n"u8));
        Dispatch();
        view.HasFocus = false;
        view.HasFocus = true;
        CollectionAssert.AreEqual(new[] { "", "", "", "\x1b[O", "", "", "\x1b[I", "" }, sink.Reports);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void SnapshotFocusDoesNotGenerateAnAdoptionReport(bool cancel, bool dispatchBeforeLoss)
    {
        using var view = new SurfaceController(ui.Enqueue) { IsWindowActive = true };
        var sink = view.Connect(TerminalStreamKind.Snapshot, (_, b) => new Sink(b));
        var (bytes, ready) = TerminalSnapshot.FromVt(new(10, 30), 0, "\x1b[?1004h"u8);
        Assert.AreEqual(TerminalPhase.ReadingSnapshot, view.State.Phase);
        view.HasFocus = true;
        sink.Binding.Write(bytes.AsSpan(0, ready));
        Assert.AreEqual(TerminalPhase.Ready, view.State.Phase);
        view.HasFocus = false;
        view.HasFocus = true;
        if (cancel) sink.Binding.Dispose();
        else sink.Binding.Write(bytes.AsSpan(ready));
        if (dispatchBeforeLoss) Dispatch();
        Assert.AreEqual(cancel ? TerminalPhase.Cancelled : TerminalPhase.Live, view.State.Phase);
        view.HasFocus = false;
        Dispatch();
        if (cancel) Assert.IsEmpty(sink.Reports);
        else CollectionAssert.AreEqual(new[] { "\x1b[O" }, sink.Reports.Where(r => r.Length > 0).ToArray());
    }

    private Sink FinishBeforeDispatch(SurfaceController view, bool focused)
    {
        view.IsWindowActive = true;
        var sink = view.Connect(TerminalStreamKind.Snapshot, (_, b) => new Sink(b));
        var (bytes, ready) = TerminalSnapshot.FromVt(new(10, 30), 0, "\x1b[?1004h"u8);
        sink.Binding.Write(bytes.AsSpan(0, ready));
        view.SetViewport(new(200, 100, 2, 2));
        view.HasFocus = focused;
        Dispatch();
        Assert.AreEqual(TerminalPhase.Ready, view.State.Phase);
        Assert.IsEmpty(sink.Notifications);
        Task.Run(() => sink.Binding.Write(bytes.AsSpan(ready))).GetAwaiter().GetResult();
        Assert.AreEqual(TerminalPhase.Live, view.State.Phase);
        Assert.IsEmpty(sink.Notifications);
        return sink;
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(FocusAction.Cover)]
    [DataRow(FocusAction.Detach)]
    public void LiveGainAfterReadyWaitsForAdoptedLayoutOrIsRevoked(FocusAction? revoke)
    {
        using var view = new SurfaceController(ui.Enqueue);
        var sink = FinishBeforeDispatch(view, focused: false);
        // FINISH won the race with native focus. The gain must already be
        // encoded, but its callback waits for both adopted metrics.
        if (revoke is null) sink.OnMeasure = () => sink.Binding.Write("\x1b[?1004l"u8);
        if (revoke == FocusAction.Cover) sink.OnResize = () => view.IsInputEnabled = false;
        if (revoke == FocusAction.Detach) sink.OnResize = sink.Binding.Dispose;
        view.HasFocus = true;
        Dispatch();
        List<object> expected = [view.State.CellSize, view.State.GridSize];
        if (revoke is null) expected.Add((true, "\x1b[I"));
        CollectionAssert.AreEqual(expected, sink.Notifications);
    }

    [TestMethod]
    public void DisposeAfterFinishBeforeDispatchReportsNativeLossOnce()
    {
        using var view = new SurfaceController(ui.Enqueue);
        var sink = FinishBeforeDispatch(view, focused: true);
        view.Dispose();
        view.HasFocus = view.IsWindowActive = false;
        Dispatch();
        CollectionAssert.AreEqual(new object[] { (false, "\x1b[O") }, sink.Notifications);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(FocusAction.Cover)]
    [DataRow(FocusAction.Detach)]
    [DataRow(FocusAction.Hide)]
    public void FirstKeyAfterFinishPublishesLayoutAndFocusBeforeInput(FocusAction? revoke)
    {
        using var view = new SurfaceController(ui.Enqueue, keyboardLayout: new FakeKeyboardLayout());
        var sink = FinishBeforeDispatch(view, focused: true);
        if (revoke == FocusAction.Cover) sink.OnResize = () => view.IsInputEnabled = false;
        if (revoke == FocusAction.Detach) sink.OnResize = sink.Binding.Dispose;
        if (revoke == FocusAction.Hide) sink.OnResize = () => { view.IsHidden = true; view.IsHidden = false; };
        sink.OnInput = () => sink.Notifications.Add("input");
        Assert.AreEqual(revoke is null, view.KeyDown(new(Windows.System.VirtualKey.Up, 0x48, true)));
        Assert.AreEqual(revoke is null ? "\x1b[A" : "", sink.Input);
        List<object> expected = [view.State.CellSize, view.State.GridSize];
        if (revoke is null) expected.AddRange(new object[] { (true, ""), "input" });
        if (revoke == FocusAction.Hide) expected.Add((true, "\x1b[I"));
        CollectionAssert.AreEqual(expected, sink.Notifications);
        Dispatch();
        CollectionAssert.AreEqual(expected, sink.Notifications);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void DisposalOnFocusLossSuppressesLaterFailureEvents(bool streamFault)
    {
        NativeMethods.Status Measure(SurfaceHandle handle, in Viewport value, out NativeMethods.LayoutResult result)
        {
            if (value.WidthPx == 200) return NativeMethods.SetViewport(handle, in value, out result);
            result = new() { GraphicsHR = unchecked((int)0x88985002) };
            return NativeMethods.Status.RenderFailed;
        }
        using var view = new SurfaceController(ui.Enqueue, display, Measure) { HasFocus = true, IsWindowActive = true };
        view.SetViewport(new(200, 100, 1, 1));
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b) { OnBlur = view.Dispose });
        sink.Binding.Write("\x1b[?1004h"u8);
        Dispatch();
        view.PresentationFailed += (_, _) => Assert.Fail("Presentation failure after disposal");
        view.Faulted += (_, _) => Assert.Fail("Stream fault after disposal");
        if (streamFault)
        {
            sink.OnReply = () => throw new IOException();
            Assert.ThrowsExactly<IOException>(() => sink.Binding.Write("\x1b[6n"u8));
        }
        else view.SetViewport(new(300, 100, 1, 1));
        Dispatch();
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = view.State);
        CollectionAssert.AreEqual(new[] { true, false }, sink.Focus);
        Assert.AreEqual(0, display.ActiveLeases);
    }

    [TestMethod]
    public void DisabledSinkStillReceivesMetadataAndCursorChangesButNeverReports()
    {
        using var view = new SurfaceController(ui.Enqueue, display) { IsWindowActive = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b) { InputMode = TerminalInputMode.Disabled });
        sink.Binding.Write("\x1b[?1004h"u8);
        view.SetViewport(new(200, 100, 1, 1));
        view.HasFocus = true;
        AssertBlockCursor(view, focused: true);
        view.IsInputEnabled = false;
        AssertBlockCursor(view, focused: false);
        CollectionAssert.AreEqual(new[] { true, false }, sink.Focus);
        CollectionAssert.AreEqual(new[] { "", "" }, sink.Reports);
    }

    public enum FocusAction { Hide, Cover, Detach, Dispose }

    [TestMethod]
    [DataRow(FocusAction.Hide)]
    [DataRow(FocusAction.Cover)]
    [DataRow(FocusAction.Detach)]
    [DataRow(FocusAction.Dispose)]
    public void ReentrantFocusCallbackCommitsEachEdgeBeforeNotifying(FocusAction action)
    {
        using var view = new SurfaceController(ui.Enqueue) { IsWindowActive = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("\x1b[?1004h"u8);
        sink.OnFocus = () =>
        {
            switch (action)
            {
                case FocusAction.Hide: view.IsHidden = true; break;
                case FocusAction.Cover: view.IsInputEnabled = false; break;
                case FocusAction.Detach: sink.Binding.Dispose(); break;
                case FocusAction.Dispose: view.Dispose(); break;
            }
        };
        view.HasFocus = true;
        view.HasFocus = false;
        Dispatch();
        if (action == FocusAction.Detach) CollectionAssert.AreEqual(new[] { "\x1b[I" }, sink.Reports);
        else CollectionAssert.AreEqual(new[] { "\x1b[I", "\x1b[O" }, sink.Reports);
    }

    [TestMethod]
    public void CoverageSuppressesOnlyUserInputAndHiddenGridClaims()
    {
        using var controller = new SurfaceController(ui.Enqueue, keyboardLayout: new FakeKeyboardLayout());
        var up = new KeyStroke(Windows.System.VirtualKey.Up, 72, true);
        void Input()
        {
            controller.KeyDown(up);
            controller.TryPaste("字");
        }
        Input(); // unconnected
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        controller.IsWindowActive = true;
        controller.HasFocus = true;
        controller.IsHidden = true;
        controller.SetViewport(Grid(controller, 10, 30));
        controller.SetViewport(Grid(controller, 12, 40));
        sink.Binding.Write("\x1b[?2004;9001h\x1b[6n"u8);
        Input();
        Assert.IsEmpty(sink.Grids);
        controller.IsInputEnabled = false;
        controller.IsHidden = false;
        controller.IsHidden = false;
        Assert.AreEqual(new TerminalGridSize(12, 40), sink.Grids.Single());
        sink.Binding.Write("\x1b[6n"u8);
        Input();
        Assert.AreEqual("", sink.Input);
        Assert.AreEqual("\x1b[1;1R\x1b[1;1R", sink.Replies);
        controller.IsInputEnabled = true;
        CollectionAssert.AreEqual(new[] { true, false, true }, sink.Focus);
        Input();
        Assert.AreEqual("\x1b[A\x1b[200~字\x1b[201~", sink.Input);
        sink.Binding.Dispose();
        var sent = sink.Input;
        Input();
        Assert.AreEqual(sent, sink.Input);
    }

    [TestMethod]
    public void RevealReportsSettledMetricsThenGridThenFocusAndDeduplicatesIndependently()
    {
        using var controller = new SurfaceController(ui.Enqueue) { IsHidden = true, HasFocus = true, IsWindowActive = true };
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        controller.SetViewport(Grid(controller, 5, 10));
        controller.SetViewport(new(1, 1, 1, 1));
        Assert.IsEmpty(sink.Notifications);
        controller.IsHidden = false;
        var cell = controller.State.CellSize;
        CollectionAssert.AreEqual(new object[] { cell, new TerminalGridSize(1, 1), (true, "") }, sink.Notifications);
        sink.Notifications.Clear();
        controller.SetViewport(new(1, 1, 2, 2));
        var scaled = controller.State.CellSize;
        Assert.AreNotEqual(cell, scaled);
        controller.SetViewport(new(2, 2, 2, 2));
        controller.SetViewport(new(2, 2, 2, 2));
        CollectionAssert.AreEqual(new object[] { scaled }, sink.Notifications);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CoverDuringMeasurementReportsLossBeforeGridAndRegainAfterGrid(bool uncover)
    {
        using var view = new SurfaceController(ui.Enqueue) { HasFocus = true, IsWindowActive = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("\x1b[?1004h"u8);
        sink.Notifications.Clear();
        sink.OnMeasure = () => view.IsInputEnabled = false;
        if (uncover) sink.OnResize = () => view.IsInputEnabled = true;
        view.SetViewport(new(200, 100, 2, 2));
        Dispatch();
        List<object> expected = [view.State.CellSize, (false, "\x1b[O"), view.State.GridSize];
        if (uncover) expected.Add((true, "\x1b[I"));
        CollectionAssert.AreEqual(expected, sink.Notifications);
    }

    [TestMethod]
    public void DetachingDuringInitialMeasurementSuppressesGridAndFocus()
    {
        using var controller = new SurfaceController(ui.Enqueue) { IsHidden = true, HasFocus = true, IsWindowActive = true };
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b) { OnMeasure = b.Dispose });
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
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b) { OnFocus = () => b.Write("published"u8) });
        Assert.AreEqual("published", controller.ReadViewportRow(0));
        controller.IsHidden = true;
        controller.SetViewport(Grid(controller, 31, 81));
        sink.OnResize = sink.Binding.Dispose;
        controller.IsHidden = false;
        CollectionAssert.AreEqual(new[] { true, false }, sink.Focus);
    }

    [TestMethod]
    public void BindingResetCannotInterruptDeliveryOfAConnectedWrite()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        var sink = controller.Connect(TerminalStreamKind.Empty, (_, binding) => new Sink(binding));
        sink.OnReply = () => Assert.ThrowsExactly<InvalidOperationException>(sink.Binding.Reset);
        sink.Binding.Write("x\x1b[6n"u8);
        Assert.AreEqual("x", controller.ReadViewportRow(0));
        sink.Binding.Reset();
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
        Assert.ThrowsExactly<IOException>(() => controller.Connect<Sink>(TerminalStreamKind.Empty, (_, binding) =>
        {
            inbound = binding;
            worker = StartWaitingWriter(binding, "pending"u8.ToArray());
            throw new IOException();
        }));
        if (disposeView) controller.Dispose();
        else inbound!.Dispose();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker!.WaitAsync(TimeSpan.FromSeconds(5)));
        // This second call deterministically observes the state a delayed waiter sees.
        Assert.ThrowsExactly<InvalidOperationException>(() => inbound!.Write("late"u8));
        Assert.ThrowsExactly<InvalidOperationException>(inbound!.Reset);
    }

    [TestMethod]
    public void CallerValidationDoesNotRetireTheSurface()
    {
        using var controller = new SurfaceController(ui.Enqueue);
        using var source = controller.OpenReadOnly(TerminalStreamKind.Empty);
        int faults = 0;
        controller.Faulted += (_, _) => faults++;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => controller.SetViewport(new(16385, 100, 1, 1)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => controller.ReadViewportRow(30));
        controller.SetViewport(Grid(controller, 12, 40));
        source.Reset();
        source.Write("still active"u8);
        Assert.AreEqual("still active", controller.ReadViewportRow(0));
        while (ui.TryDequeue(out var callback)) callback();
        Assert.AreEqual(0, faults);
    }
}
