using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.System;

namespace Porchlight.Terminal.WinUI.Tests;

public partial class TerminalInputTests
{
    private readonly ScriptedCompositionPlatform ime = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> ui = new();
    private readonly HeadlessPresentation display = new();
    private static readonly Viewport Size = new(320, 200, 1, 1);

    private SurfaceController Compose(out Sink sink, HeadlessPresentation? presentation = null)
    {
        var view = new SurfaceController(ui.Enqueue, presentation, keyboardLayout: layout,
            pointerPlatform: new FakePointerPlatform(), compositionPlatform: ime)
            { HasFocus = true, IsWindowActive = true };
        if (presentation is not null) view.SetViewport(Size);
        sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        presentation?.Tick();
        return view;
    }

    private void Pump()
    {
        while (ui.TryDequeue(out var action)) action();
    }

    public enum DeletionFailure { Throws, InvalidArgument, AccessDenied, NotImplemented, Failed, Short }

    [TestMethod]
    [DataRow(DeletionFailure.Throws)]
    [DataRow(DeletionFailure.InvalidArgument)]
    [DataRow(DeletionFailure.AccessDenied)]
    [DataRow(DeletionFailure.NotImplemented)]
    [DataRow(DeletionFailure.Failed)]
    [DataRow(DeletionFailure.Short)]
    public void CompositionDeletionFailureRevokesBeforeReturningButDeliversOnce(DeletionFailure failure)
    {
        using var view = Compose(out var sink, display);
        var old = ime.Current;
        old.Start();
        old.Edit("日本ご", (2, 3));
        if (failure == DeletionFailure.Throws) old.Deleting = () => throw new System.Runtime.InteropServices.COMException();
        else if (failure == DeletionFailure.InvalidArgument) old.Deleting = () => throw new ArgumentException();
        else if (failure == DeletionFailure.AccessDenied) old.Deleting = () => throw new UnauthorizedAccessException();
        else if (failure == DeletionFailure.NotImplemented) old.Deleting = () => throw new NotImplementedException();
        else old.DeleteResult = failure == DeletionFailure.Short ? 1 : 0;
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
    [DataRow(0x0d)]
    [DataRow(0x7f)]
    [DataRow(0x80)]
    [DataRow(0xd800)]
    [DataRow(0xdc00)]
    public void CompositionRejectsTheWholeEditAndClearsTheOverlay(int invalidCodeUnit)
    {
        using var view = Compose(out var sink, display);
        var old = ime.Current;
        old.Start();
        old.Edit("い", (0, 1));
        old.CompleteAsync();
        Pump();
        display.Tick();
        old.Edit("日" + (char)invalidCodeUnit + "本", (1, 3));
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

    public enum LocalInterruption { Paste, Pointer, Shortcut }

    [TestMethod]
    [DataRow(LocalInterruption.Paste, "!")]
    [DataRow(LocalInterruption.Pointer, "")]
    [DataRow(LocalInterruption.Shortcut, "")]
    public void CompositionInterruptionCancelsOnlyTheSuffixAndKeepsPhysicalReleases(LocalInterruption action, string expected)
    {
        using var view = Compose(out var sink, action == LocalInterruption.Pointer ? display : null);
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
            case LocalInterruption.Paste:
                Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("!").Status);
                break;
            case LocalInterruption.Pointer:
                view.PointerPressed(new(3, new(2, 2), NativeMethods.PointerButtons.Left), () => { }, () => null);
                break;
            case LocalInterruption.Shortcut:
                view.PasteRequested += (_, args) => args.Handled = true;
                layout.State = KeyboardState.LeftCtrl;
                Assert.IsTrue(view.KeyDown(new(VirtualKey.V, 0x2f)));
                layout.State = 0;
                break;
        }
        Assert.IsTrue(context.Disposed);
        Assert.IsTrue(view.KeyUp(a));
        Pump();
        Assert.AreEqual("\x1b[97u日" + expected + "\x1b[97;1:3u", sink.Bytes);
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
        using var view = Compose(out var sink, display);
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
        using var view = Compose(out var sink, reason == Interruption.Unload ? display : null);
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
    public void CompositionMissingServiceDoesNotBlockTyping()
    {
        ime.Activating = () => throw new FileNotFoundException();
        using var view = Compose(out var sink);
        Assert.IsFalse(view.HasCompositionClient);
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Enter, 0x1c)));
        Assert.AreEqual("\r", sink.Bytes);
    }

    [TestMethod]
    public void CompositionRetriesAnUnsettledPointerBindingWhenGotFocusArrives()
    {
        ime.Unavailable = true;
        using var view = Compose(out _);
        Assert.IsFalse(view.HasCompositionClient);
        ime.Unavailable = false;
        view.ConfirmKeyboardFocus();
        Assert.IsTrue(view.HasCompositionClient);
        view.ConfirmKeyboardFocus();
        Assert.AreEqual(2, ime.Activations);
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

    public enum ClipboardCommand { Copy, Paste, Confirm }

    [TestMethod]
    [DataRow(ClipboardCommand.Copy, "字")]
    [DataRow(ClipboardCommand.Paste, "字!")]
    [DataRow(ClipboardCommand.Confirm, "字ok\r")]
    public void CompositionFlushesBeforeShortcutHandlersAndApprovedBytes(ClipboardCommand command, string expected)
    {
        using var view = Compose(out var sink, display);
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
        if (command == ClipboardCommand.Confirm) Assert.AreEqual(TerminalPasteStatus.Sent, decision.TryConfirm().Status);
        else Assert.IsTrue(view.KeyDown(command == ClipboardCommand.Copy ? CopyKey : new(VirtualKey.V, 0x2f)));
        Assert.AreEqual(command != ClipboardCommand.Confirm, handled);
        context.CompleteAsync();
        Pump();
        Assert.AreEqual(1, context.Requests);
        Assert.AreEqual(expected, sink.Bytes);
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
        using var view = Compose(out var sink, pointer ? display : null);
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
        using var view = Compose(out var sink, display);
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
    [DataRow(false)]
    [DataRow(true)]
    public void CompositionNativeFaultBeforeDeliveryDropsInputOutsideTheWriteSession(bool afterAcceptance)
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
        if (!afterAcceptance) writer.OverflowReplies();
        ime.Current.CompleteAsync();
        if (afterAcceptance) writer.OverflowReplies();
        else Assert.IsFalse(ime.Current.IsCurrent);
        Assert.IsFalse(reported);
        Pump();
        Assert.IsTrue(reported);
        Assert.IsTrue(ime.Current.Disposed);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void CompositionCopyCancelsOnlyTheSuffixAfterAnUnreadPartialCommit()
    {
        using var view = Compose(out var sink, display);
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
    public void CompositionActivationObservesNativeResetBeforeTheWriterReturns()
    {
        var writer = new NativeWriterFault();
        using var view = new SurfaceController(ui.Enqueue, display, writer.Measure,
            keyboardLayout: layout, compositionPlatform: ime) { HasFocus = true, IsWindowActive = true };
        view.SetViewport(Size);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        Pump();
        display.Tick();
        var old = ime.Current;
        Task.Run(writer.SplitReset).GetAwaiter().GetResult();
        view.SetViewport(Size with { WidthPx = Size.WidthPx + 1 });
        var current = ime.Current;
        Assert.AreNotSame(old, current);
        current.Start();
        current.Edit("日", (0, 1));
        current.CompleteAsync();
        view.KeyDown(new(VirtualKey.Enter, 0x1c)); // Observe the same epoch again.
        Assert.IsTrue(current.IsCurrent);
        Pump();
        display.Tick();
        Assert.IsNotNull(current.Measure(0, 1));
        current.End();
        current.Edit("");
        current.CompleteAsync();
        Pump();
        display.Tick();
        Assert.IsFalse(view.PresentedTextBasis!.Value.Flags.HasFlag(NativeMethods.TextFlags.PreeditActive));
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CompositionDrainsDirectInsertFromReplacementActivationBeforeInput(bool paste)
    {
        using var view = Compose(out var sink);
        var old = ime.Current;
        old.Start();
        old.Edit("日本", (1, 2));
        if (!paste) old.DeleteResult = 0; // The next dispatch replaces this lease.
        old.CompleteAsync();
        ime.Activating = () =>
        {
            ime.Activating = null;
            ime.Current.Edit("新");
            ime.Current.CompleteAsync();
        };
        if (paste) Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("!").Status);
        else Assert.IsTrue(view.KeyDown(new(VirtualKey.Right, 0x4d, true)));
        Assert.IsTrue(old.Disposed);
        Assert.AreEqual(paste ? "日新!" : "日新\x1b[C", sink.Bytes);
        Pump();
        Assert.HasCount(3, sink.Input);
    }

    [TestMethod]
    public void CompositionNestedDispatchKeepsAcceptedReleaseAndDoesNotReenterDrain()
    {
        using var view = Compose(out var sink);
        sink.Binding.Write("\x1b[>10u"u8);
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        view.CharacterReceived('a', a.ScanCode);
        view.KeyDown(a with { WasDown = true }); // repeat text still deferred
        foreach (var text in new[] { "日", "本" })
        {
            ime.Current.Edit(text);
            ime.Current.CompleteAsync();
        }
        sink.OnInput = () =>
        {
            sink.OnInput = null;
            Assert.IsTrue(view.KeyUp(a));
            Assert.IsFalse(view.KeyUp(a));
            Assert.IsTrue(view.KeyDown(new(VirtualKey.Enter, 0x1c)));
            Assert.IsTrue(view.CharacterReceived('!', 0));
            Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("paste").Status);
            Assert.AreEqual("\x1b[97u日\x1b[97;1:3u\x1b[13u!", sink.Bytes);
        };
        Pump();
        Assert.AreEqual("\x1b[97u日\x1b[97;1:3u\x1b[13u!本", sink.Bytes);
    }

    [TestMethod]
    public void CompositionClickAfterEndCancelsOnlyTheUnobservedSuffix()
    {
        using var view = Compose(out var sink, display);
        var old = ime.Current;
        old.Start();
        old.End();
        old.Edit("日本", (1, 2));
        view.PointerPressed(new(1, new(2, 2), NativeMethods.PointerButtons.Left), () => { }, () => null);
        Assert.IsTrue(old.IsCurrent);
        old.CompleteAsync();
        Pump();
        Assert.AreEqual("日", sink.Bytes);
        Assert.IsTrue(old.Disposed);
        display.Tick();
        Assert.IsFalse(view.PresentedTextBasis!.Value.Flags.HasFlag(NativeMethods.TextFlags.PreeditActive));
    }

    [TestMethod]
    public void CompositionDirectInsertPrecedesMouseReportEvenWithoutPreview()
    {
        using var view = Compose(out var sink, display);
        sink.Binding.Write("\x1b[?1000;1006h"u8);
        ime.Current.Edit("日");
        ime.Current.CompleteAsync();
        Assert.IsTrue(view.PointerPressed(new(1, new(2, 2), NativeMethods.PointerButtons.Left),
            () => { }, () => new PointerLease(() => { })));
        Assert.AreEqual("日\x1b[<0;1;1M", sink.Bytes);
        Pump();
        Assert.HasCount(2, sink.Input);
    }

    [TestMethod]
    public void CompositionRetiredDeletionDoesNotMaskReplacementNotifications()
    {
        using var view = Compose(out var sink);
        var retired = ime.Current;
        retired.Edit("stale");
        view.HasFocus = false;
        view.HasFocus = true;
        var current = ime.Current;
        retired.Deleting = () =>
        {
            current.Start();
            current.Edit("日本", (1, 2));
            current.CompleteAsync();
            Pump(); // A nested wakeup cannot deliver under the outer edit session.
            Assert.IsEmpty(sink.Input);
            Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("!").Status);
            current.End();
            current.Edit("本");
        };
        retired.CompleteAsync();
        Assert.IsTrue(current.Scheduled);
        Assert.AreEqual("", retired.Text);
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Right, 0x4d, true)));
        Assert.AreEqual("日本\x1b[C", sink.Bytes);
        current.CompleteAsync();
        Pump();
        Assert.HasCount(3, sink.Input);
    }

    [TestMethod]
    [DataRow(VirtualKey.C, 0x2e, false, "\x03")]
    [DataRow(VirtualKey.C, 0x2e, true, "\x03")]
    [DataRow(VirtualKey.V, 0x2f, false, "\x16")]
    [DataRow(VirtualKey.V, 0x2f, true, "")]
    public void CompositionShortcutRegistrationChangesCannotClaimOrdinaryKeys(
        VirtualKey key, int scan, bool registered, string expected)
    {
        using var view = Compose(out var sink);
        void Read(object? sender, TerminalPasteRequestedEventArgs args) => Assert.Fail("Unexpected paste");
        void Copy(object? sender, TerminalClipboardWriteRequestedEventArgs args) => Assert.Fail("Unexpected copy");
        if (registered)
        {
            view.PasteRequested += Read;
            view.ClipboardWriteRequested += Copy;
        }
        sink.OnInput = () =>
        {
            sink.OnInput = null;
            view.PasteRequested -= Read;
            view.ClipboardWriteRequested -= Copy;
            view.PasteRequested += Read;
            view.ClipboardWriteRequested += Copy;
        };
        layout.State = KeyboardState.LeftCtrl;
        ime.Current.Edit("字");
        Assert.IsTrue(view.KeyDown(new(key, (byte)scan)));
        Assert.AreEqual("字" + expected, sink.Bytes);
    }

    [TestMethod]
    public void CompositionCommitAndCancelTakeEffectWhilePresentationIsHeld()
    {
        using var view = Compose(out var sink, display);
        var context = ime.Current;
        context.Start();
        context.Edit("に", (0, 1));
        context.CompleteAsync();
        Pump();
        display.Tick();
        var frozen = display.Pixels;
        var basis = view.PresentedTextBasis;
        sink.Binding.Write("\x1b[?2026h"u8);
        context.Edit("日本", (1, 2));
        context.CompleteAsync();
        Pump();
        Assert.AreEqual("日", sink.Bytes);
        var beforeCancel = view.State.Revision;
        context.End();
        context.Edit("");
        context.CompleteAsync();
        Pump();
        Assert.IsTrue(view.State.RenderHold);
        Assert.IsGreaterThan(beforeCancel, view.State.Revision);
        Assert.AreSame(frozen, display.Pixels);
        Assert.AreEqual(basis, view.PresentedTextBasis);
        Assert.IsNull(display.Pending);
        Assert.IsNull(context.Measure(0, 0));
        sink.Binding.Write("\x1b[?2026l"u8);
        Pump();
        display.Tick();
        Assert.IsFalse(view.PresentedTextBasis!.Value.Flags.HasFlag(NativeMethods.TextFlags.PreeditActive));
        Assert.IsNotNull(context.Measure(0, 0));
        Assert.AreEqual("日", sink.Input.Single().Bytes);
    }

    [TestMethod]
    public void CompositionEmptyPasteKeepsSettledPreviewAndLease()
    {
        using var view = Compose(out var sink, display);
        var context = ime.Current;
        context.Start();
        context.Edit("日", (0, 1));
        context.CompleteAsync();
        Assert.AreEqual(TerminalPasteStatus.Empty, view.TryPaste("").Status);
        Pump();
        display.Tick();
        Assert.IsTrue(context.IsCurrent);
        Assert.IsNotNull(context.Measure(0, 1));
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void CompositionDirectInsertPrecedesSecondaryClickRequest()
    {
        using var view = Compose(out var sink, display);
        bool requested = false;
        view.PasteRequested += (_, args) =>
        {
            Assert.AreEqual("日", sink.Bytes);
            requested = args.Handled = true;
        };
        ime.Current.Edit("日");
        ime.Current.CompleteAsync();
        view.PointerPressed(new(1, new(2, 2), NativeMethods.PointerButtons.Right), () => { }, () => null);
        Assert.IsTrue(requested);
        Pump();
        Assert.HasCount(1, sink.Input);
    }

    [TestMethod]
    public void CompositionStagesOnlyFinalizedPrefixesAndPublishesPreviewAndCancel()
    {
        using var view = Compose(out var sink, display);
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
