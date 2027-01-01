using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;
using Windows.System;
using static Porchlight.Terminal.WinUI.NativeMethods.PointerButtons;

namespace Porchlight.Terminal.WinUI.Tests;

public partial class TerminalInputTests
{
    [TestMethod]
    [DataRow(TerminalPasteTrigger.Keyboard)]
    [DataRow(TerminalPasteTrigger.SecondaryClick)]
    public void PlaygroundChecksModeAfterReadingAndConfirmsOnlyTheRejectedText(TerminalPasteTrigger trigger)
    {
        using var view = Open(out var sink);
        var read = new TaskCompletionSource<string>();
        int reads = 0;
        var notices = new List<bool>();
        var host = new PlaygroundPaste(() => view, () => () => { reads++; return read.Task; }, notices.Add);
        view.PasteRequested += host.PasteRequested;
        RequestClipboardPaste(view, trigger);
        sink.Binding.Write("\x1b[?2004h"u8);
        read.SetResult("a\r\nb");
        Assert.AreEqual((TerminalUserInputKind.Paste, "\x1b[200~a\nb\x1b[201~"), sink.Input.Single());
        Assert.IsEmpty(notices);

        read = new();
        RequestClipboardPaste(view, trigger);
        sink.Binding.Write("\x1b[?2004l"u8);
        read.SetResult("second\n");
        Assert.HasCount(1, sink.Input);
        Assert.IsTrue(notices.Single());
        view.HasFocus = false;
        read = new();
        read.SetResult("changed");
        host.Confirm();
        host.Confirm();
        Assert.AreEqual(2, reads);
        CollectionAssert.AreEqual(new[] { true, false }, notices);
        Assert.HasCount(2, sink.Input);
        Assert.AreEqual((TerminalUserInputKind.Paste, "second\r"), sink.Input[1]);
    }

    [TestMethod]
    public void NewerPasteWinsWhenClipboardReadsCompleteOutOfOrder()
    {
        using var view = Open(out var sink);
        var first = new TaskCompletionSource<string>();
        var second = new TaskCompletionSource<string>();
        var reads = new Queue<Task<string>>(new[] { first.Task, second.Task });
        var notices = new List<bool>();
        var host = new PlaygroundPaste(() => view, () => reads.Dequeue, notices.Add);
        view.PasteRequested += host.PasteRequested;
        RequestClipboardPaste(view, TerminalPasteTrigger.Keyboard);
        RequestClipboardPaste(view, TerminalPasteTrigger.SecondaryClick);
        second.SetResult("new\n");
        first.SetResult("old\n");
        host.Confirm();
        Assert.AreEqual((TerminalUserInputKind.Paste, "new\r"), sink.Input.Single());
        CollectionAssert.AreEqual(new[] { true, false }, notices);
    }

    [TestMethod]
    [DataRow(TerminalPasteTrigger.Keyboard)]
    [DataRow(TerminalPasteTrigger.SecondaryClick)]
    public void MissingFormatLeavesTheKeyAloneButEmptyAndFailedReadsConsumeTheGesture(TerminalPasteTrigger trigger)
    {
        using var view = Open(out var sink);
        ClipboardTextReader? read = null;
        var host = new PlaygroundPaste(() => view, () => read, _ => Assert.Fail("Unexpected paste notice"));
        view.PasteRequested += host.PasteRequested;
        layout.State = KeyboardState.LeftCtrl;
        KeyStroke key = new(VirtualKey.V, 0x2f);
        view.KeyDown(key);
        view.KeyUp(key);
        Assert.AreEqual((TerminalUserInputKind.Keyboard, "\x16"), sink.Input.Single());
        sink.Input.Clear();
        read = () => Task.FromResult("");
        RequestClipboardPaste(view, trigger);
        read = () => throw new InvalidOperationException("Clipboard unavailable");
        RequestClipboardPaste(view, trigger);
        var delayed = new TaskCompletionSource<string>();
        read = () => delayed.Task;
        RequestClipboardPaste(view, trigger);
        delayed.SetException(new InvalidOperationException("Clipboard owner exited"));
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(TerminalPasteTrigger.Keyboard)]
    [DataRow(TerminalPasteTrigger.SecondaryClick)]
    public void PlaygroundDiscardsInterruptedReadsAndRevokedConfirmations(TerminalPasteTrigger trigger)
    {
        using var view = Open(out var sink);
        using var other = Open(out var otherSink);
        var current = view;
        var read = new TaskCompletionSource<string>();
        var notices = new List<bool>();
        var host = new PlaygroundPaste(() => current, () => () => read.Task, notices.Add);
        view.PasteRequested += host.PasteRequested;
        void ReplaceHandler()
        {
            view.PasteRequested -= host.PasteRequested;
            view.PasteRequested += host.PasteRequested;
        }
        foreach (var interrupt in new Action[] { () => { view.HasFocus = false; view.HasFocus = true; },
            ReplaceHandler, sink.Binding.Reset, () => sink.Binding.Write("\u001bc"u8), () => current = other })
        {
            read = new();
            RequestClipboardPaste(view, trigger);
            interrupt();
            read.SetResult("stale\n");
            current = view;
            Assert.IsEmpty(notices);
        }
        foreach (var revoke in new Action[] { host.Dismiss, ReplaceHandler, sink.Binding.Reset, () => current = other })
        {
            RequestClipboardPaste(view, trigger);
            Assert.IsTrue(notices[^1]);
            revoke();
            host.Confirm();
            current = view;
            host.Confirm();
            Assert.IsFalse(notices[^1]);
        }
        read = new();
        RequestClipboardPaste(view, trigger);
        view.Dispose();
        read.SetResult("disposed\n");
        Assert.IsFalse(notices[^1]);
        Assert.IsEmpty(sink.Input);
        Assert.IsEmpty(otherSink.Input);
    }

    [TestMethod]
    public void ToolbarPasteReplacesTheClipboardWarningAndSwitchingViewsRevokesIt()
    {
        using var view = Open(out var sink);
        using var other = Open(out var otherSink);
        var current = view;
        var notices = new List<bool>();
        var host = new PlaygroundPaste(() => current, () => () => Task.FromResult("old\n"), notices.Add);
        view.PasteRequested += host.PasteRequested;
        RequestClipboardPaste(view, TerminalPasteTrigger.Keyboard);
        host.PasteSample(view, text => view.TryPaste(text), Specimen.UnsafePaste);
        host.Confirm();
        Assert.AreEqual((TerminalUserInputKind.Paste, "a [201~b"), sink.Input.Single());
        RequestClipboardPaste(view, TerminalPasteTrigger.SecondaryClick);
        view.IsHidden = true;
        current = other;
        host.Dismiss();
        current = view;
        view.IsHidden = false;
        host.Confirm();
        Assert.HasCount(1, sink.Input);
        Assert.IsEmpty(otherSink.Input);
        CollectionAssert.AreEqual(new[] { true, false, true, false, true, false }, notices);
    }

    [TestMethod]
    public void LiveTerminalResetClearsTheWarningOnStateChanged()
    {
        var ui = new Queue<Action>();
        using var view = new SurfaceController(ui.Enqueue);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, binding) => new Sink(binding));
        var notices = new List<bool>();
        var host = new PlaygroundPaste(() => view, () => null, notices.Add);
        view.StateChanged += (_, _) => host.Refresh(view.State.Phase == TerminalPhase.Live);
        host.PasteSample(view, text => view.TryPaste(text), Specimen.UnsafePaste);
        sink.Binding.Write("ordinary output"u8);
        while (ui.TryDequeue(out var dispatch)) dispatch();
        Assert.IsTrue(notices.Single());

        sink.Binding.Write("\u001bc"u8);
        while (ui.TryDequeue(out var reset)) reset();
        Assert.AreEqual(TerminalPhase.Live, view.State.Phase);
        CollectionAssert.AreEqual(new[] { true, false }, notices);
        host.Confirm();
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void DismissalWhileClosingTheWarningCancelsApproval()
    {
        using var view = Open(out var sink);
        PlaygroundPaste? host = null;
        var notices = new List<bool>();
        host = new(() => view, () => null, visible =>
        {
            notices.Add(visible);
            if (!visible) host!.Dismiss();
        });
        host.PasteSample(view, text => view.TryPaste(text), Specimen.UnsafePaste);
        host.Confirm();
        CollectionAssert.AreEqual(new[] { true, false }, notices);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void ToolbarSampleRequiresConsentEvenInBracketedModeAndNeverOpensTheClipboard()
    {
        using var view = Open(out var sink);
        view.HasFocus = false;
        sink.Binding.Write("\x1b[?2004h"u8);
        var notices = new List<bool>();
        int opens = 0;
        var host = new PlaygroundPaste(() => view, () => { opens++; return null; }, notices.Add);
        host.PasteSample(view, text => view.TryPaste(text), Specimen.UnsafePaste);
        host.Dismiss();
        host.Confirm();
        Assert.IsEmpty(sink.Input);
        Assert.AreEqual(0, opens);
        host.PasteSample(view, text => view.TryPaste(text), Specimen.UnsafePaste);
        host.Confirm();
        Assert.AreEqual((TerminalUserInputKind.Paste, "\x1b[200~a [201~b\x1b[201~"), sink.Input.Single());
        CollectionAssert.AreEqual(new[] { true, false, true, false }, notices);
        Assert.AreEqual(0, opens);
    }

    private void RequestClipboardPaste(SurfaceController view, TerminalPasteTrigger trigger)
    {
        if (trigger == TerminalPasteTrigger.SecondaryClick)
        {
            Assert.IsTrue(view.PointerPressed(new(1, new(2, 8), Right), () => view.HasFocus = true,
                () => throw new AssertFailedException("Unexpected capture")));
            return;
        }
        layout.State = KeyboardState.LeftCtrl;
        KeyStroke key = new(VirtualKey.V, 0x2f);
        Assert.IsTrue(view.KeyDown(key));
        Assert.IsTrue(view.KeyDown(key with { WasDown = true }));
        Assert.IsTrue(view.CharacterReceived('\x16', key.ScanCode));
        Assert.IsTrue(view.KeyUp(key));
    }
}
