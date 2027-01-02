using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;
using Windows.System;
using Windows.Win32;
using Windows.Win32.UI.TextServices;
using Windows.Win32.UI.WindowsAndMessaging;
using static Windows.Win32.UI.TextServices.TF_CONTEXT_EDIT_CONTEXT_FLAGS;

namespace Porchlight.Terminal.WinUI.Tests;

public partial class TerminalInputTests
{
    // A separate TSF client edits the focused document, just like a text service.
    private sealed class TextService : ITfEditSession, ITfCompositionSink, ITfTextEditSink
    {
        private readonly uint id;
        private readonly ITfContext context;
        private Action<ITfContext, uint> write = null!;

        internal TextService()
        {
            var manager = WinUITsfPlatform.ThreadManager();
            ((ITfClientId)manager).GetClientId(Guid.NewGuid(), out id);
            manager.GetFocus(out var document);
            document.GetTop(out context);
        }

        internal void Insert(string text) => Write((context, cookie) =>
        {
            context.GetEnd(cookie, out var end);
            end.SetText(cookie, 0, text, text.Length);
        });

        internal ITfComposition StartComposition(string text)
        {
            ITfComposition composition = null!;
            Write((context, cookie) =>
            {
                context.GetStart(cookie, out var range);
                range.SetText(cookie, 0, text, text.Length);
                ((ITfContextComposition)context).StartComposition(cookie, range, this, out composition);
            });
            return composition;
        }

        internal void CommitPrefix(ITfComposition composition, int length) => Write((context, cookie) =>
        {
            ((ITfContextOwnerServices)context).CreateRange(length, length, out var next);
            composition.ShiftStart(cookie, next);
        });

        internal void Cancel(ITfComposition composition) => Write((_, cookie) =>
        {
            composition.GetRange(out var range);
            range.SetText(cookie, 0, "", 0);
            composition.EndComposition(cookie);
        });

        internal void Write(Action<ITfContext, uint> edit) => Request(TF_ES_READWRITE, edit);

        private void Request(TF_CONTEXT_EDIT_CONTEXT_FLAGS access, Action<ITfContext, uint> edit)
        {
            write = edit;
            context.RequestEditSession(id, this, TF_ES_SYNC | access, out var session).ThrowOnFailure();
            session.ThrowOnFailure();
        }

        internal (Rectangle Bounds, bool Clipped) Extent(int start = 0, int end = 0)
        {
            (Rectangle, bool) result = default;
            Request(TF_ES_READ, (target, cookie) =>
            {
                ((ITfContextOwnerServices)target).CreateRange(start, end, out var range);
                target.GetActiveView(out var view);
                view.GetTextExt(cookie, range, out var rect, out var clipped);
                result = (rect, clipped);
            });
            return result;
        }

        private Action? notification;

        internal void DuringEndEdit(Action action, Action edit)
        {
            var source = (ITfSource)context;
            source.AdviseSink(typeof(ITfTextEditSink).GUID, this, out var cookie);
            notification = action;
            try { edit(); }
            finally { source.UnadviseSink(cookie); }
        }

        public void OnEndEdit(ITfContext target, uint cookie, ITfEditRecord record) => notification!();
        public void DoEditSession(uint cookie) => write(context, cookie);
        public void OnCompositionTerminated(uint cookie, ITfComposition composition) { }
    }

    private SurfaceController TsfView(Func<bool>? focused = null, Func<TsfLayout?>? placement = null) =>
        new(ui.Enqueue, placement is null ? null : display, keyboardLayout: layout,
            compositionPlatform: new WinUITsfPlatform(() => new(0, focused ?? (() => true), placement ?? (() => null))))
            { HasFocus = true, IsWindowActive = true };

    private SurfaceController OpenTsf(out Sink sink, Func<bool>? focused = null)
    {
        var view = TsfView(focused);
        sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        Assert.IsTrue(view.HasCompositionClient);
        return view;
    }

    private SurfaceController OpenTsfSpecimen(ImeSpecimen sample, out Specimen sink)
    {
        var view = TsfView();
        sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Specimen(b, TerminalInputMode.Vt));
        sink.StartIme(sample);
        Pump();
        Assert.IsTrue(view.HasCompositionClient);
        return view;
    }

    private void DispatchTsf()
    {
        // Only this test's isolated STA. Let the real TF_ES_ASYNC request run
        // and unwind before draining the controller's dispatcher.
        while (TestNative.PeekMessage(out var message, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_REMOVE))
            TestNative.DispatchMessage(message);
        Pump();
    }

    [STATestMethod]
    public void TsfPartialCommitRetiresOnlyTheFinalizedRangeAndCancelsTheSuffix()
    {
        using var view = OpenTsf(out var sink);
        var writer = new TextService();
        var composition = writer.StartComposition("日本");
        DispatchTsf();
        Assert.IsTrue(view.IsComposing);
        Assert.IsEmpty(sink.Input);
        writer.CommitPrefix(composition, 1);
        DispatchTsf();
        Assert.AreEqual("日", sink.Bytes);
        Assert.IsTrue(view.IsComposing);
        writer.Cancel(composition);
        DispatchTsf();
        Assert.IsFalse(view.IsComposing);
        Assert.AreEqual("日", sink.Bytes);
    }

    [STATestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TsfResetKeepsTheDeliveredPrefixButNotTheSuffixOnImmediateRetype(bool splitRis)
    {
        using var view = OpenTsfSpecimen(ImeSpecimen.Repeated("中文"), out var sink);
        var writer = new TextService();
        // The stale suffix must not be able to stand in for the next expected insert.
        var composition = writer.StartComposition("中字");
        DispatchTsf();
        writer.CommitPrefix(composition, 1);
        DispatchTsf();
        Assert.AreEqual("A · 3/12 bytes · sends 1", sink.ImeStatus);
        Assert.IsTrue(view.IsComposing);
        if (splitRis) sink.SplitRisAsync().GetAwaiter().GetResult();
        else sink.Binding.Reset();
        Assert.IsFalse(view.HasCompositionClient);
        // The old document is still accessible until the UI processes the reset.
        writer.Write((_, cookie) => composition.EndComposition(cookie));
        Assert.AreEqual("A · 3/12 bytes · sends 1", sink.ImeStatus);
        DispatchTsf();
        Assert.IsTrue(view.HasCompositionClient);
        Assert.IsFalse(view.IsComposing);
        Assert.AreEqual("A · 3/12 bytes · sends 1", sink.ImeStatus);
        new TextService().Insert("文");
        DispatchTsf();
        Assert.AreEqual("A · 6/12 bytes · sends 2", sink.ImeStatus);
    }

    [STATestMethod]
    public void TsfRetiringTheOldViewDoesNotClearTheNewViewsDocumentFocus()
    {
        using var first = OpenTsf(out var original);
        new TextService().Insert("日");
        using var second = OpenTsf(out var replacement);
        first.HasFocus = false;
        new TextService().Insert("本");
        DispatchTsf();
        Assert.IsEmpty(original.Input);
        Assert.AreEqual("本", replacement.Bytes);
    }

    [STATestMethod]
    public void TsfLostBindingAtCompositionEndCannotSwallowSubsequentTyping()
    {
        bool focused = true;
        using var view = OpenTsf(out var sink, () => focused);
        var writer = new TextService();
        var composition = writer.StartComposition("日");
        DispatchTsf();
        Assert.IsTrue(view.IsComposing);
        focused = false;
        writer.Write((_, cookie) => composition.EndComposition(cookie));
        focused = true;
        DispatchTsf();
        view.KeyDown(new(VirtualKey.Right, 0x4d, true));
        Assert.AreEqual("\x1b[C", sink.Bytes);
        Assert.IsFalse(view.IsComposing);
    }

    [STATestMethod]
    public void TsfQueuedEditCannotFollowAChangedInputWindowBeforeXamlFocusLoss()
    {
        bool focused = true;
        using var view = OpenTsf(out var sink, () => focused);
        new TextService().Insert("日");
        focused = false;
        DispatchTsf();
        Assert.IsEmpty(sink.Input);
        Assert.IsFalse(view.HasCompositionClient);
        view.HasFocus = false;
        focused = true;
        view.HasFocus = true;
        new TextService().Insert("本");
        DispatchTsf();
        Assert.AreEqual("本", sink.Bytes);
    }

    [STATestMethod]
    public void TsfForcedReadOnlyRefusalPassesTheKeyOnceButRejectsPasteUntilAsyncCompletion()
    {
        using var view = OpenTsf(out var sink);
        var writer = new TextService();
        var approval = view.TryPaste("unsafe\n").Confirmation!;
        writer.Insert("日");
        // Deliberately dispatch from an external read-only notification. This
        // is NOT evidence about the refusal rate during real WinUI dispatch.
        TerminalPasteStatus? paste = null, confirm = null;
        System.Diagnostics.Trace.TraceInformation("IME test only: forcing dispatch inside read-only OnEndEdit");
        writer.DuringEndEdit(() =>
        {
            view.KeyDown(new(VirtualKey.Right, 0x4d, true));
            paste = view.TryPaste("paste").Status;
            confirm = approval.TryConfirm().Status;
        }, () => writer.Insert("本"));
        Assert.AreEqual(TerminalPasteStatus.Ineligible, paste);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, confirm);
        Assert.AreEqual("\x1b[C", sink.Bytes);
        DispatchTsf();
        Assert.AreEqual("\x1b[C日本", sink.Bytes);
        Assert.AreEqual(2, sink.Input.Count);
    }

    [STATestMethod]
    [DataRow(0)]
    [DataRow(int.MaxValue)]
    public void TsfUnknownDisplayAttributeDoesNotDropTheCommitOrRetireTheDocument(int atom)
    {
        using var view = OpenTsf(out var sink);
        var writer = new TextService();
        writer.Write((context, cookie) =>
        {
            context.GetStart(cookie, out var range);
            range.SetText(cookie, 0, "日", 1);
            context.GetProperty(TestNative.GUID_PROP_ATTRIBUTE, out var property);
            property.SetValue(cookie, range, atom);
        });
        DispatchTsf();
        writer.Insert("本");
        DispatchTsf();
        Assert.AreEqual("日本", sink.Bytes);
    }

    [STATestMethod]
    public void TsfInterimSelectionKeepsTheLastSyllableLocalUntilFinalized()
    {
        using var view = OpenTsf(out var sink);
        var writer = new TextService();
        writer.Write((context, cookie) =>
        {
            context.GetStart(cookie, out var range);
            range.SetText(cookie, 0, "한ㄱ", 2);
            ((ITfContextOwnerServices)context).CreateRange(1, 2, out var interim);
            context.SetSelection(cookie, 1, [new() { range = interim,
                style = new() { ase = TfActiveSelEnd.TF_AE_NONE, fInterimChar = true } }]);
        });
        DispatchTsf();
        Assert.AreEqual("한", sink.Bytes);
        Assert.IsTrue(view.IsComposing);
        writer.Write((context, cookie) =>
        {
            context.GetEnd(cookie, out var end);
            context.SetSelection(cookie, 1, [new() { range = end, style = new() { ase = TfActiveSelEnd.TF_AE_END } }]);
        });
        DispatchTsf();
        Assert.AreEqual("한ㄱ", sink.Bytes);
        Assert.IsFalse(view.IsComposing);
    }

    [STATestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TsfUnrelatedWritesLeaveThePresentedInterimRangeAvailable(bool changeLanguage)
    {
        using var view = TsfView(placement: () => new(Size, 1, new(0, 0, 320, 200), r => r));
        view.SetViewport(Size);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        var writer = new TextService();
        writer.Write((context, cookie) =>
        {
            context.GetStart(cookie, out var range);
            range.SetText(cookie, 0, "한", 1);
            context.SetSelection(cookie, 1, [new() { range = range,
                style = new() { ase = TfActiveSelEnd.TF_AE_NONE, fInterimChar = true } }]);
        });
        DispatchTsf();
        display.Tick();
        var before = writer.Extent(0, 1);
        sink.Binding.Write("\x1b[?2026h"u8);
        writer.Write((context, cookie) =>
        {
            if (!changeLanguage) return;
            ((ITfContextOwnerServices)context).CreateRange(0, 1, out var range);
            context.GetProperty(TestNative.GUID_PROP_LANGID, out var language);
            language.SetValue(cookie, range, 0x0412);
        });
        Assert.AreEqual(before, writer.Extent(0, 1));
        DispatchTsf();
        Assert.AreEqual(before, writer.Extent(0, 1));
        Assert.IsEmpty(sink.Input);
    }

    private const int NoLayout = unchecked((int)0x80040206); // TS_E_NOLAYOUT

    private void AssertGreenCaret(Rectangle bar, int stride)
    {
        Assert.IsTrue(bar.Width > 0 && bar.Height > 0);
        for (int y = bar.Top; y < bar.Bottom; y++)
            for (int x = bar.Left; x < bar.Right; x++)
                Assert.AreEqual(0xff00ff00u, display.Pixels[y * stride + x]);
    }

    [STATestMethod]
    public void TsfRightEdgeRangeMatchesThePaintedOverlayAndCancellationRestoresTheRow()
    {
        int stride = (int)Size.WidthPx;
        using var view = TsfView(placement: () => new(Size, 1, new(0, 0, stride, (int)Size.HeightPx), r => r));
        view.SetViewport(Size);
        Assert.IsTrue(view.TrySetAppearance(new() { Cursor = new(0, 255, 0) }));
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("\x1b[?25l"u8);
        sink.Binding.Write(ImeSpecimen.RightEdge);
        Pump();
        display.Tick();
        Assert.IsFalse(view.State.Cursor.IsVisible);
        Assert.IsTrue(view.State.Scrollbar.Maximum > 0);
        var before = display.Pixels;
        var writer = new TextService();
        var composition = writer.StartComposition("中文");
        writer.Write((context, cookie) =>
        {
            context.GetEnd(cookie, out var end);
            context.SetSelection(cookie, 1, [new() { range = end, style = new() { ase = TfActiveSelEnd.TF_AE_END } }]);
        });
        DispatchTsf();
        display.Tick();
        var (bounds, clipped) = writer.Extent(0, 2);
        Assert.IsFalse(clipped);
        int right = view.State.GridSize.Columns * (int)view.State.CellSize.WidthPx;
        Assert.AreEqual(right, bounds.Right);
        Assert.AreEqual(4 * (int)view.State.CellSize.WidthPx, bounds.Width);
        var bar = writer.Extent(2, 2).Bounds;
        Assert.IsTrue(bounds.Contains(bar) && bar.Right == right);
        AssertGreenCaret(bar, stride);
        // The solid underlay makes the entire shifted rectangle observable.
        for (int i = 0; i < before.Length; i++)
            if ((before[i] != display.Pixels[i]) != bounds.Contains(i % stride, i / stride))
                Assert.Fail($"Unexpected overlay coverage at pixel {i}");
        writer.Cancel(composition);
        DispatchTsf();
        display.Tick();
        CollectionAssert.AreEqual(before, display.Pixels);
        Assert.IsEmpty(sink.Input);
    }

    [STATestMethod]
    [DataRow(320, 640)]
    [DataRow(640, 320)]
    public void TsfRightEdgeCancellationMatchesTheSameResizeWithoutComposition(int from, int to)
    {
        var initial = Size with { WidthPx = (uint)from };
        var resized = initial with { WidthPx = (uint)to };
        Sink StartRightEdge(SurfaceController target)
        {
            target.SetViewport(initial);
            Assert.IsTrue(target.TrySetAppearance(new() { Background = new(0, 0, 0), Cursor = new(0, 255, 0) }));
            var source = target.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
            source.Binding.Write(ImeSpecimen.RightEdge);
            Pump();
            display.Tick();
            return source;
        }

        uint[] control;
        TerminalState state;
        using (var baseline = new SurfaceController(ui.Enqueue, display) { HasFocus = true, IsWindowActive = true })
        {
            StartRightEdge(baseline);
            baseline.SetViewport(resized);
            Pump();
            display.Tick();
            // Ordinary VT cells reflow. A freshly drawn full-width band is not the control.
            state = display.Last.State;
            control = display.Pixels;
        }

        var panel = initial;
        using var view = TsfView(placement: () => new(panel, 1,
            new(0, 0, (int)panel.WidthPx, (int)panel.HeightPx), r => r));
        var sink = StartRightEdge(view);
        var writer = new TextService();
        const int cells = 6;
        var composition = writer.StartComposition(new string('a', cells));
        DispatchTsf();
        display.Tick();
        panel = resized;
        view.SetViewport(panel);
        Pump();
        display.Tick();
        Assert.AreEqual(state.Cursor, display.Last.State.Cursor);
        var (box, clipped) = writer.Extent(0, cells);
        Assert.IsFalse(clipped);
        int column = Math.Min(state.Cursor.Column, state.GridSize.Columns - cells);
        int width = (int)state.CellSize.WidthPx, height = (int)state.CellSize.HeightPx;
        Assert.AreEqual(new Rectangle(column * width, state.Cursor.Row * height, cells * width, height), box);
        // Away from the margin the collapsed end caret follows the text box.
        var caret = writer.Extent(cells, cells).Bounds;
        Assert.AreEqual(box.Right, caret.Left);
        AssertGreenCaret(caret, to);
        var overlay = Rectangle.Union(box, caret);
        // Only glyph ink adds red above the underline, not a black fill or a green cursor.
        var inkArea = Rectangle.Inflate(box, 0, -height / 4);
        bool hasInk = false;
        for (int i = 0; i < control.Length; i++)
        {
            if (control[i] == display.Pixels[i]) continue;
            int x = i % to, y = i / to;
            if (!overlay.Contains(x, y)) Assert.Fail($"Pixel {i} changed outside the measured text and caret");
            if (inkArea.Contains(x, y) && (display.Pixels[i] & 0xff0000) != 0) hasInk = true;
        }
        Assert.IsTrue(hasInk, "No glyph ink inside the measured text range");
        writer.Cancel(composition);
        DispatchTsf();
        display.Tick();
        CollectionAssert.AreEqual(control, display.Pixels);
        Assert.IsEmpty(sink.Input);
    }

    [STATestMethod]
    public void TsfScaleOnlyChangeRequiresMatchingPresentationWithoutAnyDipResize()
    {
        var panel = Size;
        using var view = TsfView(placement: () => new(panel, panel.ScaleX,
            new(0, 0, (int)panel.WidthPx, (int)panel.HeightPx), r => new(r.X + 8, r.Y + 12, r.Width, r.Height)));
        view.SetViewport(panel);
        view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        display.Tick();
        var writer = new TextService();
        Assert.AreEqual(new Point(8, 12), writer.Extent().Bounds.Location);
        panel = new(640, 400, 2, 2);
        view.NotifyCompositionLayout();
        Assert.AreEqual(NoLayout, Assert.ThrowsExactly<COMException>(() => writer.Extent()).HResult);
        view.SetViewport(panel);
        Pump();
        Assert.AreEqual(NoLayout, Assert.ThrowsExactly<COMException>(() => writer.Extent()).HResult);
        display.Tick();
        Assert.AreEqual(new Point(16, 24), writer.Extent().Bounds.Location);
    }

    [STATestMethod]
    public void TsfCaretTracksSignedMovesButRequiresThePresentedViewportAndObservedDocument()
    {
        var viewport = new Viewport(320, 200, 2, 2);
        var client = new Rectangle(-500, -100, 600, 500);
        using var view = TsfView(placement: () => new(viewport, 1.5, client,
            r => new(r.X + 10, r.Y + 20, r.Width, r.Height)));
        view.SetViewport(viewport);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        var writer = new TextService();
        void Pending() => Assert.AreEqual(NoLayout,
            Assert.ThrowsExactly<COMException>(() => writer.Extent()).HResult);
        Pending();
        display.Tick();
        var (bounds, clipped) = writer.Extent();
        Assert.IsFalse(clipped);
        Assert.AreEqual(new Point(-485, -70), bounds.Location);
        Assert.AreEqual((int)Math.Round(view.State.CellSize.HeightPx * 0.75), bounds.Height);
        client.Offset(20, -30);
        Assert.AreEqual(new Point(-465, -100), writer.Extent().Bounds.Location);
        viewport = viewport with { WidthPx = 321 };
        Pending();
        viewport = viewport with { WidthPx = 320 };
        client = Rectangle.Empty;
        Assert.AreEqual((Rectangle.Empty, true), writer.Extent());
        client = new(-500, -100, 600, 500);
        var composition = writer.StartComposition("日本");
        Pending();
        DispatchTsf();
        Pending();
        display.Tick();
        var rangeBounds = writer.Extent(0, 1).Bounds;
        Assert.AreEqual(bounds.Location, rangeBounds.Location);
        // Round the transformed edge, not the width in isolation.
        Assert.AreEqual(view.State.CellSize.WidthPx * 1.5, rangeBounds.Width, 0.5);
        sink.Binding.Write("\x1b[?2026h"u8);
        writer.Write((_, cookie) => composition.EndComposition(cookie));
        DispatchTsf();
        Assert.AreEqual("日本", sink.Bytes);
        Pending(); // The frame still shows the old suffix.
        sink.Binding.Write("\x1b[?2026l"u8);
        Pump();
        display.Tick();
        Assert.AreEqual(bounds, writer.Extent().Bounds);
    }

    [STATestMethod]
    public void TsfSpecimenChecksOrderedReceiptsWithoutEchoingUnexpectedInput()
    {
        using var view = OpenTsfSpecimen(ImeSpecimen.Korean(), out var sink);
        var writer = new TextService();
        writer.Insert("하");
        DispatchTsf();
        Assert.AreEqual("B · 3/9 bytes · sends 1", sink.ImeStatus);
        writer.Insert("난");
        view.KeyDown(new(VirtualKey.Right, 0x4d, true));
        DispatchTsf();
        Assert.AreEqual("B · 9/9 bytes · sends 3", sink.ImeStatus);
        writer.Insert("unexpected");
        DispatchTsf();
        Assert.AreEqual("B · mismatch · sends 4", sink.ImeStatus);
    }

    [STATestMethod]
    [DataRow("中文", 6, 3)]
    [DataRow("😀", 4, 2)]
    [DataRow("é", 2, 2)]
    [DataRow("@", 1, 2)]
    public void TsfSpecimenCountsAnIndependentIdenticalScanZeroInsert(string text, int utf8Bytes, int expectedSends)
    {
        using var view = OpenTsfSpecimen(ImeSpecimen.Repeated(text), out var sink);
        new TextService().Insert(text);
        DispatchTsf();
        Assert.AreEqual($"A · {utf8Bytes}/{2 * utf8Bytes} bytes · sends 1", sink.ImeStatus);
        foreach (char unit in text) view.CharacterReceived(unit, 0);
        DispatchTsf();
        Assert.AreEqual($"A · {2 * utf8Bytes}/{2 * utf8Bytes} bytes · sends {expectedSends}", sink.ImeStatus);
        view.CharacterReceived('!', 0);
        Assert.AreEqual($"A · mismatch · sends {expectedSends + 1}", sink.ImeStatus);
    }

    [TestMethod]
    public void ImeReceiverDistinguishesAnEarlyArrowFromLostOrDuplicateInput()
    {
        var sink = ImeSpecimen.Korean();
        sink.Receive("하"u8, TerminalUserInputKind.Keyboard);
        sink.Receive("\x1b[C"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual("B · 6/9 bytes · sends 2 · early arrow", sink.Status);
        sink.Receive("난"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual("B · 9/9 bytes · sends 3 · early arrow", sink.Status);
        sink.Receive("\x1b[C"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual("B · mismatch · sends 4", sink.Status);
    }

    [STATestMethod]
    public void TsfDirectInsertFlushesBeforeAPassedArrowAndRetiresThePrefix()
    {
        using var view = OpenTsf(out var sink);
        var writer = new TextService();
        writer.Insert("日本");
        Assert.IsEmpty(sink.Input);
        view.KeyDown(new(VirtualKey.Right, 0x4d, true));
        Assert.AreEqual("日本\x1b[C", sink.Bytes);
        writer.Insert("日本");
        view.KeyDown(new(VirtualKey.Left, 0x4b, true));
        Pump();
        Assert.AreEqual("日本\x1b[C日本\x1b[D", sink.Bytes);
    }
}
