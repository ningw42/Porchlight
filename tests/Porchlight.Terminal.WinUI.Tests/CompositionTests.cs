using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.System;

namespace Porchlight.Terminal.WinUI.Tests;

public partial class TerminalInputTests
{
    private readonly ScriptedCompositionPlatform ime = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> ui = new();
    private readonly HeadlessPresentation display = new();
    private static readonly Viewport Size = new(320, 200, 1, 1);

    private SurfaceController Compose(out Sink sink)
    {
        var view = new SurfaceController(ui.Enqueue, display, keyboardLayout: layout,
            pointerPlatform: new FakePointerPlatform(), compositionPlatform: ime)
            { HasFocus = true, IsWindowActive = true };
        view.SetViewport(Size);
        sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        display.Tick();
        return view;
    }

    private void Pump()
    {
        while (ui.TryDequeue(out var action)) action();
    }

    [TestMethod]
    [DataRow(-2)] // exception from the document
    [DataRow(-1)] // failed deletion
    [DataRow(1)]  // short deletion
    public void CompositionDeletionFailureRevokesBeforeReturningButDeliversOnce(int actual)
    {
        using var view = Compose(out var sink);
        var old = ime.Current;
        old.Start();
        old.Edit("日本ご", (2, 3));
        if (actual == -2) old.Deleting = () => throw new System.Runtime.InteropServices.COMException();
        else old.DeleteResult = actual;
        old.CompleteAsync();
        old.Deleting = null;
        Assert.IsFalse(old.IsCurrent || old.Disposed);
        Assert.IsEmpty(sink.Input);
        Pump();
        Assert.IsTrue(old.Disposed);
        Assert.AreNotSame(old, ime.Current);
        display.Tick();
        Assert.IsFalse(view.PresentedTextBasis!.Value.Flags.HasFlag(NativeMethods.TextFlags.PreeditActive));
        old.DelayedWrite();
        Assert.AreEqual("", old.Text);
        Assert.AreEqual("日本", sink.Input.Single().Bytes);
    }

    [TestMethod]
    [DataRow("日\r本")]
    [DataRow("日\x7f本")]
    [DataRow("日\u0080本")]
    public void CompositionRejectsTheWholeEditAndClearsTheOverlay(string invalid)
    {
        using var view = Compose(out var sink);
        var old = ime.Current;
        old.Start();
        old.Edit("い", (0, 1));
        old.CompleteAsync();
        Pump();
        display.Tick();
        old.Edit(invalid, (1, 3));
        old.CompleteAsync();
        Assert.AreEqual("", old.Text);
        Assert.IsFalse(old.IsCurrent || old.Scheduled);
        Pump();
        display.Tick();
        Assert.IsFalse(view.PresentedTextBasis!.Value.Flags.HasFlag(NativeMethods.TextFlags.PreeditActive));
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CompositionCommitPrecedesPassedKeyEvenBeforeThePostedDrain(bool asyncCompleted)
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        context.Edit("하난");
        if (asyncCompleted) context.CompleteAsync();
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Right, 0x4d, true)));
        Assert.AreEqual("하난\x1b[C", sink.Bytes);
        Assert.AreEqual(asyncCompleted ? 0 : 1, context.Requests);
        if (!asyncCompleted) context.CompleteAsync();
        Pump();
        Assert.AreEqual(1, context.Deletes);
        Assert.AreEqual(2, sink.Input.Count);
    }

    [TestMethod]
    [DataRow(-2147467259, null)]
    [DataRow(0, -2147220992)]
    public void CompositionRefusalPassesTheKeyOnceButNeverSchedulesOrForwardsPaste(int outer, int? inner)
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        var decision = view.TryPaste("risk\n").Confirmation!;
        context.Result = new(outer, inner);
        context.Edit("字");
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Up, 0x48, true)));
        Assert.AreEqual("\x1b[A", sink.Bytes);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("paste").Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("").Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, decision.TryConfirm().Status);
        view.PasteRequested += (_, _) => Assert.Fail("Do not start a clipboard read");
        layout.State = KeyboardState.LeftCtrl;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.V, 0x2f)));
        Assert.AreEqual(5, context.Requests);
        context.CompleteAsync();
        Pump();
        Assert.AreEqual(TerminalPasteStatus.Ineligible, decision.TryConfirm().Status);
        Assert.AreEqual("\x1b[A字", sink.Bytes);
        Assert.AreEqual(2, sink.Input.Count);
    }

    [TestMethod]
    public void CompositionOwnsRepeatsAndCompanionsButNotAnotherAcceptedReleaseOrScanZero()
    {
        using var view = Compose(out var sink);
        sink.Binding.Write("\x1b[>10u"u8);
        KeyStroke a = new(VirtualKey.A, 0x1e), enter = new(VirtualKey.Enter, 0x1c);
        view.KeyDown(a);
        view.CharacterReceived('a', a.ScanCode);
        var context = ime.Current;
        context.Start();
        context.Edit("に", (0, 1));
        Assert.IsTrue(view.KeyDown(enter));
        Assert.IsTrue(view.KeyUp(a));
        Assert.AreEqual("\x1b[97u\x1b[97;1:3u", sink.Bytes);
        Assert.AreEqual(0, context.Requests);
        context.End();
        context.Edit("日");
        Assert.IsTrue(view.KeyDown(enter with { WasDown = true }));
        Assert.IsTrue(view.CharacterReceived('\r', enter.ScanCode));
        Assert.IsTrue(view.KeyUp(enter));
        Assert.IsTrue(view.CharacterReceived('日', 0));
        Assert.AreEqual("\x1b[97u\x1b[97;1:3u日日", sink.Bytes);
        Assert.AreEqual(1, context.Requests);
    }

    [TestMethod]
    [DataRow("paste")]
    [DataRow("pointer")]
    [DataRow("shortcut")]
    public void CompositionInterruptionCancelsOnlyTheSuffixAndKeepsPhysicalReleases(string action)
    {
        using var view = Compose(out var sink);
        sink.Binding.Write("\x1b[>10u"u8);
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        view.CharacterReceived('a', a.ScanCode);
        var context = ime.Current;
        context.Start();
        context.Edit("日本", (1, 2));
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("unobserved").Status);
        context.CompleteAsync();
        switch (action)
        {
            case "paste":
                Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("!").Status);
                break;
            case "pointer":
                view.PointerPressed(new(3, new(2, 2), NativeMethods.PointerButtons.Left), () => { }, () => null);
                break;
            case "shortcut":
                view.PasteRequested += (_, args) => args.Handled = true;
                layout.State = KeyboardState.LeftCtrl;
                Assert.IsTrue(view.KeyDown(new(VirtualKey.V, 0x2f)));
                layout.State = 0;
                break;
        }
        Assert.IsTrue(context.Disposed);
        Assert.IsTrue(view.KeyUp(a));
        Pump();
        Assert.AreEqual("\x1b[97u日" + (action == "paste" ? "!" : "") + "\x1b[97;1:3u", sink.Bytes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompositionResetDropsAcceptedInputAndPressBeforeUiNotification(bool splitRis)
    {
        using var view = Compose(out var sink);
        sink.Binding.Write("\x1b[>10u"u8);
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        view.CharacterReceived('a', a.ScanCode);
        var old = ime.Current;
        old.Edit("字");
        old.CompleteAsync();
        old.Edit("stale");
        Task.Run(() =>
        {
            if (splitRis)
            {
                sink.Binding.Write("\x1b"u8);
                sink.Binding.Write("c"u8);
            }
            else sink.Binding.Reset();
            sink.Binding.Write("\x1b[>10u"u8);
        }).GetAwaiter().GetResult();
        Assert.IsFalse(old.IsCurrent);
        Assert.IsFalse(view.KeyUp(a));
        Assert.AreEqual("\x1b[97u", sink.Bytes);
        var current = ime.Current;
        current.Edit("新");
        old.CompleteAsync();
        Assert.AreEqual("新", current.Text);
        current.CompleteAsync();
        Pump();
        Assert.AreSame(current, ime.Current);
        Assert.AreEqual("\x1b[97u新", sink.Bytes);
    }

    [TestMethod]
    public void CompositionMeasuresOnlyTheRetiredSuffixOnMatchingPresentedFrames()
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        var width = (int)view.State.CellSize.WidthPx;
        Assert.IsNotNull(context.Measure(0, 0));
        context.Start();
        context.Edit("本字", (1, 2));
        Assert.IsNull(context.Measure(0, 0));
        context.CompleteAsync();
        Assert.IsNull(context.Measure(0, 1));
        Pump();
        display.Tick();
        var box = context.Measure(0, 1);
        Assert.IsNotNull(box);
        Assert.AreEqual(2 * width, box.Value.RightPx - box.Value.LeftPx);
        Assert.IsNull(context.Measure(0, 2));
        int notified = context.LayoutChanges;
        sink.Binding.Write("\x1b[?2026habc"u8);
        Assert.AreEqual(box, context.Measure(0, 1));
        context.Edit("字", (0, 1)); // Same text is not the same document.
        context.CompleteAsync();
        Pump();
        Assert.IsNull(display.Pending);
        Assert.IsNull(context.Measure(0, 1));
        sink.Binding.Write("\x1b[?2026l"u8);
        Pump();
        display.Tick();
        Assert.AreEqual(3 * width, context.Measure(0, 1)?.LeftPx);
        Assert.IsGreaterThan(notified, context.LayoutChanges);
        view.SetViewport(Size with { WidthPx = Size.WidthPx + 1 });
        Assert.IsNull(context.Measure(0, 1));
        display.AfterDraw = () => display.Failures.Enqueue(NativeMethods.Status.RenderFailed);
        display.Tick();
        Assert.IsNull(context.Measure(0, 1));
        display.AfterDraw = null;
        view.SetViewport(Size);
        display.Tick();
        Assert.IsNotNull(context.Measure(0, 1));
        sink.Binding.Reset();
        Assert.IsNull(context.Measure(0, 1));
        Pump();
        Assert.IsNull(ime.Current.Measure(0, 0));
        display.Tick();
        Assert.IsNotNull(ime.Current.Measure(0, 0));
    }

    [TestMethod]
    [DataRow(Interruption.Focus)]
    [DataRow(Interruption.Window)]
    [DataRow(Interruption.Hide)]
    [DataRow(Interruption.Cover)]
    [DataRow(Interruption.Unload)]
    [DataRow(Interruption.End)]
    [DataRow(Interruption.Detach)]
    [DataRow(Interruption.Fault)]
    [DataRow(Interruption.Dispose)]
    public void CompositionPrefixSurvivesFocusLossButNotStreamRetirement(Interruption reason)
    {
        using var view = Compose(out var sink);
        var old = ime.Current;
        old.Start();
        old.Edit("日本", (1, 2));
        old.CompleteAsync();
        old.End();
        Interrupt(view, sink, reason);
        Assert.IsFalse(old.IsCurrent);
        old.CompleteAsync();
        Pump();
        Assert.IsTrue(old.Disposed);
        Assert.AreEqual("", old.Text);
        if (reason is Interruption.End or Interruption.Detach or Interruption.Fault or Interruption.Dispose)
            Assert.IsEmpty(sink.Input);
        else
        {
            Assert.AreEqual("日", sink.Input.Single().Bytes);
            Assert.IsTrue(ime.Current.IsCurrent);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompositionDrainPopsBeforeReentryAndNeverRetriesThrowingDelivery(bool throws)
    {
        using var view = Compose(out var sink);
        var decision = view.TryPaste("confirm\n").Confirmation!;
        var context = ime.Current;
        context.Edit("日");
        context.CompleteAsync();
        sink.OnInput = () =>
        {
            Assert.IsFalse(ime.InSession);
            Assert.IsTrue(Task.Run(() => view.State).Wait(TimeSpan.FromSeconds(2)));
            Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("nested").Status);
            Assert.AreEqual(TerminalPasteStatus.Ineligible, decision.TryConfirm().Status);
            context.Edit("日");
            context.CompleteAsync();
            Pump();
            Assert.HasCount(1, sink.Input);
            sink.OnInput = null;
            if (throws) throw new IOException();
        };
        if (throws) Assert.ThrowsExactly<IOException>(Pump);
        Pump();
        Assert.AreEqual("日日", sink.Bytes);
        Assert.HasCount(2, sink.Input);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompositionUnavailableNeverFaultsOrdinaryTyping(bool throws)
    {
        ime.Unavailable = true;
        if (throws) ime.Activating = () => throw new System.Runtime.InteropServices.COMException();
        using var view = Compose(out var sink);
        Assert.IsFalse(ime.Current.IsCurrent);
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Enter, 0x1c)));
        Assert.AreEqual("\r", sink.Bytes);
        Assert.AreEqual(1, ime.Activations);
        ime.Activating = null;
        ime.Unavailable = false;
        view.HasFocus = false;
        view.HasFocus = true;
        Assert.IsTrue(ime.Current.IsCurrent);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompositionProcessKeyCannotLeakARegularRepeatAfterCommit(bool initiating)
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        if (!initiating) context.Start();
        view.KeyDown(new((VirtualKey)0xe5, 0x1c));
        if (initiating) context.Start();
        context.End();
        context.Edit("字");
        view.KeyDown(new(VirtualKey.Enter, 0x1c, WasDown: true));
        view.KeyUp(new(VirtualKey.Enter, 0x1c));
        Assert.AreEqual("字", sink.Bytes);
    }

    [TestMethod]
    public void CompositionNoDeliveryOrReentrantPasteDuringPrefixDeletion()
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        context.Edit("字");
        context.Deleting = () =>
        {
            Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("nested").Status);
            Assert.IsEmpty(sink.Input);
        };
        context.CompleteAsync();
        Pump();
        Assert.AreEqual("字", sink.Bytes);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(0x38)]
    public void CompositionPreservesAltNumberCorrelationAndIndependentInsert(int scan)
    {
        using var view = Compose(out var sink);
        layout.State = KeyboardState.LeftAlt | KeyboardState.NumLock;
        KeyStroke alt = new(VirtualKey.Menu, 0x38), digit = new(VirtualKey.NumberPad1, 0x4f);
        view.KeyDown(alt);
        view.KeyDown(digit);
        view.KeyUp(digit);
        layout.State = 0;
        ime.Current.Edit("字");
        view.KeyUp(alt);
        view.CharacterReceived('字', (byte)scan);
        Assert.AreEqual("字字", sink.Bytes);
    }

    [TestMethod]
    [DataRow("copy")]
    [DataRow("paste")]
    [DataRow("confirm")]
    public void CompositionFlushesBeforeShortcutHandlersAndApprovedBytes(string command)
    {
        using var view = Compose(out var sink);
        sink.Binding.Write("hello"u8);
        Pump();
        display.Tick();
        Select(view);
        var decision = view.TryPaste("ok\n").Confirmation!;
        var context = ime.Current;
        context.Edit("字");
        layout.State = KeyboardState.LeftCtrl;
        bool handled = false;
        view.ClipboardWriteRequested += (_, _) =>
        {
            Assert.AreEqual("字", sink.Bytes);
            handled = true;
        };
        view.PasteRequested += (_, args) =>
        {
            Assert.AreEqual("字", sink.Bytes);
            handled = args.Handled = true;
            Assert.AreEqual(TerminalPasteStatus.Sent, args.TryPaste("!").Status);
        };
        if (command == "confirm") Assert.AreEqual(TerminalPasteStatus.Sent, decision.TryConfirm().Status);
        else Assert.IsTrue(view.KeyDown(command == "copy" ? CopyKey : new(VirtualKey.V, 0x2f)));
        Assert.AreEqual(command != "confirm", handled);
        context.CompleteAsync();
        Pump();
        Assert.AreEqual(1, context.Requests);
        Assert.AreEqual(command switch { "copy" => "字", "paste" => "字!", _ => "字ok\r" }, sink.Bytes);
    }

    [TestMethod]
    public void CompositionReentrantActivationDisposesOnlyTheSupersededContext()
    {
        using var view = Compose(out var sink);
        view.HasFocus = false;
        ScriptedCompositionPlatform.Context? retired = null;
        ime.Activating = () =>
        {
            ime.Activating = null;
            retired = ime.Current;
            view.HasFocus = false;
            view.HasFocus = true;
        };
        view.HasFocus = true;
        Assert.IsTrue(retired?.Disposed);
        ime.Current.Edit("日");
        Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("!").Status);
        Assert.AreEqual("日!", sink.Bytes);
    }

    [TestMethod]
    public void CompositionThrowingFlushConsumesTheApproval()
    {
        using var view = Compose(out var sink);
        var decision = view.TryPaste("approved\n").Confirmation!;
        sink.OnInput = () => throw new IOException();
        ime.Current.Edit("字");
        Assert.ThrowsExactly<IOException>(() => decision.TryConfirm());
        Assert.IsFalse(decision.IsPending);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, decision.TryConfirm().Status);
        Assert.AreEqual("字", sink.Bytes);
    }

    [TestMethod]
    public void CompositionActivationCannotPasteAheadOfAnUnreadEdit()
    {
        using var view = Compose(out var sink);
        view.HasFocus = false;
        ime.Activating = () =>
        {
            ime.Current.Edit("日");
            Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("!").Status);
        };
        view.HasFocus = true;
        ime.Current.CompleteAsync();
        Pump();
        Assert.AreEqual("日", sink.Bytes);
    }

    [TestMethod]
    public void CompositionOwnsEnterEvenWhenTheSinkPumpsDispatch()
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        context.Start();
        context.Edit("日本", (1, 2));
        context.CompleteAsync();
        KeyStroke enter = new(VirtualKey.Enter, 0x1c);
        sink.OnInput = () =>
        {
            sink.OnInput = null;
            Assert.IsTrue(view.KeyDown(enter));
        };
        Pump();
        context.End();
        context.Edit("本");
        view.KeyDown(enter with { WasDown = true });
        view.KeyUp(enter);
        Assert.AreEqual("日本", sink.Bytes);
    }

    [TestMethod]
    public void CompositionPasteShortcutWaitsForTheUnreadPrefixButNeverQueuesPaste()
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        context.Start();
        context.Edit("日本", (1, 2));
        view.PasteRequested += (_, _) => Assert.Fail("Unordered read");
        layout.State = KeyboardState.LeftCtrl;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.V, 0x2f)));
        Assert.IsTrue(context.IsCurrent);
        context.CompleteAsync();
        Pump();
        Assert.AreEqual("日", sink.Bytes);
        Assert.IsTrue(context.Disposed);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompositionDrainCannotMoveAPasteGestureToAReplacementHandler(bool pointer)
    {
        using var view = Compose(out var sink);
        void Read(object? sender, TerminalPasteRequestedEventArgs args) => Assert.Fail("Stale clipboard read");
        view.PasteRequested += Read;
        sink.OnInput = () =>
        {
            view.PasteRequested -= Read;
            view.PasteRequested += Read;
        };
        var context = ime.Current;
        context.Start();
        context.Edit("日本", (1, 2));
        context.CompleteAsync();
        if (pointer) view.PointerPressed(new(1, new(2, 2), NativeMethods.PointerButtons.Right), () => { }, () => null);
        else
        {
            layout.State = KeyboardState.LeftCtrl;
            Assert.IsTrue(view.KeyDown(new(VirtualKey.V, 0x2f)));
        }
        Assert.AreEqual("日", sink.Bytes);
    }

    [TestMethod]
    public void CompositionRefusalReportsOnlyTheTwoStatuses()
    {
        using var view = Compose(out _);
        ime.Current.Edit("specimen");
        ime.Current.Result = new(0, unchecked((int)0x80040200));
        using var messages = new StringWriter();
        using var listener = new System.Diagnostics.TextWriterTraceListener(messages);
        System.Diagnostics.Trace.Listeners.Add(listener);
        try { view.KeyDown(new(VirtualKey.Up, 0x48, true)); }
        finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
        StringAssert.Contains(messages.ToString(), "request=00000000, session=80040200");
        Assert.IsFalse(messages.ToString().Contains("specimen"));
    }

    [TestMethod]
    public void CompositionPointerPressIsReservedBeforePrefixDelivery()
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        context.Start();
        context.Edit("日本", (1, 2));
        context.CompleteAsync();
        var sample = new PointerSample(1, new(2, 2), NativeMethods.PointerButtons.Left);
        sink.OnInput = () => Assert.IsFalse(view.PointerPressed(sample with { Id = 2 }, () => { },
            () => new PointerLease(() => { })));
        Assert.IsTrue(view.PointerPressed(sample, () => { }, () => new PointerLease(() => { })));
        Assert.AreEqual("日", sink.Bytes);
        view.PointerCanceled(sample.Id);
    }

    [TestMethod]
    public void CompositionPasteRetiresKnownUnsettledRangesEvenAfterTheLastEnd()
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        context.Start();
        context.End();
        context.Edit("日本", (1, 2));
        context.CompleteAsync();
        view.KeyDown(new(VirtualKey.Enter, 0x1c));
        Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("!").Status);
        Assert.IsTrue(context.Disposed);
        Assert.AreEqual("日!", sink.Bytes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompositionFlushCannotCarryADispatchAcrossReentrantFocusLoss(bool shortcut)
    {
        using var view = Compose(out var sink);
        view.PasteRequested += (_, _) => Assert.Fail("Revoked gesture");
        sink.OnInput = () =>
        {
            view.HasFocus = false;
            view.HasFocus = true;
        };
        ime.Current.Edit("日");
        if (shortcut) layout.State = KeyboardState.LeftCtrl;
        view.KeyDown(shortcut ? new(VirtualKey.V, 0x2f) : new(VirtualKey.Right, 0x4d, true));
        Assert.AreEqual("日", sink.Bytes);
    }

    [TestMethod]
    public void CompositionFaultDuringApplyPublishesAfterLeavingTheWriteSession()
    {
        var writer = new NativeWriterFault();
        using var view = new SurfaceController(ui.Enqueue, display, writer.Measure,
            keyboardLayout: layout, compositionPlatform: ime) { HasFocus = true, IsWindowActive = true };
        view.SetViewport(Size);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        bool reported = false;
        view.Faulted += (_, _) =>
        {
            Assert.IsFalse(ime.InSession);
            reported = true;
        };
        ime.Current.Edit("字");
        writer.OverflowReplies();
        ime.Current.CompleteAsync();
        Assert.IsFalse(ime.Current.IsCurrent || reported);
        Pump();
        Assert.IsTrue(reported);
        Assert.IsTrue(ime.Current.Disposed);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void CompositionCopyCancelsOnlyTheSuffixAfterAnUnreadPartialCommit()
    {
        using var view = Compose(out var sink);
        sink.Binding.Write("hello"u8);
        Pump();
        display.Tick();
        Select(view);
        string? copied = null;
        view.ClipboardWriteRequested += (_, args) => copied = args.Text;
        var context = ime.Current;
        context.Start();
        context.Edit("日本", (1, 2));
        layout.State = KeyboardState.LeftCtrl;
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.AreEqual("hello", copied);
        context.CompleteAsync();
        Pump();
        Assert.AreEqual("日", sink.Bytes);
        Assert.IsTrue(context.Disposed);
    }

    [TestMethod]
    public void CompositionStagesOnlyFinalizedPrefixesAndPublishesPreviewAndCancel()
    {
        using var view = Compose(out var sink);
        var context = ime.Current;
        var before = display.Pixels;
        context.Start();
        context.Edit("にほん", (0, 3));
        context.CompleteAsync();
        Assert.AreEqual(0, context.Deletes);
        Assert.IsNull(display.Pending);
        Pump();
        display.Tick();
        Assert.IsFalse(before.SequenceEqual(display.Pixels));
        Assert.IsEmpty(sink.Input);
        context.Edit("日ほん", (1, 3));
        context.CompleteAsync();
        Assert.AreEqual("ほん", context.Text);
        Assert.IsFalse(context.Scheduled);
        Assert.IsEmpty(sink.Input);
        context.End();
        context.Edit("");
        context.CompleteAsync();
        Pump();
        display.Tick();
        CollectionAssert.AreEqual(before, display.Pixels);
        Assert.AreEqual((TerminalUserInputKind.Keyboard, "日"), sink.Input.Single());
        Assert.AreEqual(1, context.Deletes);
    }
}
