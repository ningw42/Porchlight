using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.System;
using Porchlight.Terminal.Playground;
using static Porchlight.Terminal.WinUI.NativeMethods.PointerButtons;

namespace Porchlight.Terminal.WinUI.Tests;

internal static class SelectionDrag
{
    internal static PointerPosition Extend(SurfaceController view, int columns = 5, int row = 0)
    {
        var cell = view.State.CellSize;
        var end = new PointerPosition(columns * cell.WidthPx - 1, cell.HeightPx * (row + 0.5));
        Assert.IsTrue(view.PointerUpdated(new(1, end, Left), isRelease: false));
        return end;
    }
}

public partial class TerminalInputTests
{
    public enum CopyScreen { ReadOnly, Disabled, Ended }

    [TestMethod]
    [DataRow(CopyScreen.ReadOnly)]
    [DataRow(CopyScreen.Disabled)]
    [DataRow(CopyScreen.Ended)]
    public void CopyDoesNotEnableTypingOrPaste(CopyScreen phase)
    {
        using var view = new SurfaceController(_ => { }, keyboardLayout: layout, pointerPlatform: new FakePointerPlatform())
        {
            HasFocus = true, IsWindowActive = true
        };
        var sink = phase == CopyScreen.ReadOnly ? null : view.Connect(TerminalStreamKind.Empty,
            (_, b) => new ModeSink(b, () => phase == CopyScreen.Disabled ? TerminalInputMode.Disabled : TerminalInputMode.Vt));
        using var source = sink?.Binding ?? view.OpenReadOnly(TerminalStreamKind.Empty);
        source.Write("hello"u8);
        if (phase == CopyScreen.Ended) source.Complete();
        Select(view);
        var writes = new List<string>();
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        layout.State = KeyboardState.LeftCtrl;
        view.HasFocus = false;
        Assert.IsFalse(view.KeyDown(CopyKey));
        view.HasFocus = true;
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.IsTrue(view.CharacterReceived('\x03', CopyKey.ScanCode));
        Assert.IsTrue(view.KeyDown(CopyKey with { WasDown = true }));
        Assert.IsTrue(view.KeyUp(CopyKey));
        Assert.IsFalse(view.KeyDown(CopyKey));
        Assert.IsFalse(view.KeyDown(new(VirtualKey.V, 0x2f)));
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Tab, 15)));
        Assert.IsFalse(view.CharacterReceived('z', 0));
        Assert.IsFalse(view.TryPaste("disabled"));
        CollectionAssert.AreEqual(new[] { "hello" }, writes);
        if (sink is not null) Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void NoWriterAndTrimmedEmptySelectionsLeaveCtrlCToTheProgram()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello"u8);
        layout.State = KeyboardState.LeftCtrl;
        Select(view);
        view.KeyDown(CopyKey);
        view.KeyUp(CopyKey);
        Assert.AreEqual("hello", view.ReadSelectedText());
        view.ClipboardWriteRequested += (_, _) => Assert.Fail("Unexpected copy");
        layout.State |= KeyboardState.LeftSuper;
        Assert.IsFalse(view.KeyDown(CopyKey));
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        Assert.IsFalse(view.KeyDown(CopyKey));
        view.KeyUp(CopyKey);
        Assert.AreEqual("hello", view.ReadSelectedText());
        Select(view, row: 1);
        layout.State = KeyboardState.LeftCtrl;
        view.KeyDown(CopyKey);
        view.KeyUp(CopyKey);
        Assert.IsTrue(view.State.HasSelection);
        Assert.AreEqual("\x03\x03", sink.Bytes);
    }

    [TestMethod]
    public void ClipboardRegistrationIsExclusiveAndCanBeReplacedDuringDelivery()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello"u8);
        Select(view);
        var writes = new List<string>();
        void Second(object? sender, TerminalClipboardWriteRequestedEventArgs args)
        {
            writes.Add("second:" + args.Text);
            view.Dispose();
        }
        void First(object? sender, TerminalClipboardWriteRequestedEventArgs args)
        {
            writes.Add("first:" + args.Text);
            view.ClipboardWriteRequested -= First;
            view.ClipboardWriteRequested += Second;
        }
        view.ClipboardWriteRequested += First;
        Assert.ThrowsExactly<InvalidOperationException>(() => view.ClipboardWriteRequested += Second);
        view.ClipboardWriteRequested -= Second;
        layout.State = KeyboardState.LeftCtrl | KeyboardState.LeftShift;
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.IsTrue(view.KeyUp(CopyKey));
        Assert.IsTrue(view.KeyDown(CopyKey));
        view.KeyUp(CopyKey);
        CollectionAssert.AreEqual(new[] { "first:hello", "second:hello" }, writes);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void PasteRequiresTheOriginalClaimAndRegistrationEvenIfTheSameDelegateReturns()
    {
        using var view = Open(out var sink);
        var requests = new List<TerminalPasteRequestedEventArgs>();
        void Handle(object? sender, TerminalPasteRequestedEventArgs args)
        {
            Assert.AreEqual(TerminalPasteTrigger.Keyboard, args.Trigger);
            requests.Add(args);
            args.Handled = requests.Count > 1;
        }
        view.PasteRequested += Handle;
        Assert.ThrowsExactly<InvalidOperationException>(() => view.PasteRequested += Handle);
        layout.State = KeyboardState.LeftCtrl;
        KeyStroke paste = new(VirtualKey.V, 0x2f);
        for (int i = 0; i < 3; i++)
        {
            view.KeyDown(paste);
            view.KeyUp(paste);
        }
        requests[0].Handled = true;
        Assert.IsFalse(requests[0].TryPaste("late claim"));
        Assert.IsFalse(requests[1].TryPaste(""));
        Assert.IsFalse(requests[1].TryPaste("already consumed"));
        view.PasteRequested -= Handle;
        view.PasteRequested += Handle;
        Assert.IsFalse(requests[2].TryPaste("stale"));
        Assert.AreEqual((TerminalUserInputKind.Keyboard, "\x16"), sink.Input.Single());
    }

    [TestMethod]
    public void SecondaryClickRespectsSelectionMeaningAndBothHandlerCapabilities()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello"u8);
        var writes = new List<string>();
        var requests = new List<TerminalPasteRequestedEventArgs>();
        void Read(object? sender, TerminalPasteRequestedEventArgs args)
        {
            Assert.AreEqual(TerminalPasteTrigger.SecondaryClick, args.Trigger);
            Assert.IsFalse(view.State.HasSelection);
            requests.Add(args);
            args.Handled = true;
        }
        bool RightClick(KeyModifiers mods = 0) => view.PointerPressed(new(1, new(2, 8), Right, mods),
            () => view.HasFocus = true, () => throw new AssertFailedException("Local right-click captured"));
        Assert.IsFalse(view.CopyOnSelection);
        Select(view);
        view.PasteRequested += Read;
        Assert.IsFalse(RightClick());
        Assert.AreEqual("hello", view.ReadSelectedText());
        Assert.IsEmpty(requests);
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        Assert.IsTrue(RightClick());
        Assert.IsFalse(view.State.HasSelection);
        Assert.IsTrue(RightClick());
        Assert.IsFalse(requests.Single().IsShiftPressed);
        Assert.IsFalse(requests[0].TryPaste(""));
        Select(view, row: 1);
        view.PasteRequested -= Read;
        Assert.IsFalse(RightClick());
        Assert.IsTrue(view.State.HasSelection);
        view.PasteRequested += Read;
        Assert.IsTrue(RightClick());
        Select(view);
        view.CopyOnSelection = true;
        view.PasteRequested -= Read;
        Assert.IsFalse(RightClick());
        view.PasteRequested += Read;
        view.IsWindowActive = false;
        Assert.IsFalse(RightClick());
        Assert.AreEqual("hello", view.ReadSelectedText());
        view.IsWindowActive = true;
        view.HasFocus = false;
        Assert.IsTrue(RightClick(KeyModifiers.Shift));
        Assert.HasCount(3, requests);
        Assert.IsTrue(requests[2].IsShiftPressed);
        Assert.IsTrue(requests[2].TryPaste("pasted"));
        Assert.IsFalse(requests[1].TryPaste("lost focus"));
        Assert.AreEqual((TerminalUserInputKind.Paste, "pasted"), sink.Input.Single());
        CollectionAssert.AreEqual(new[] { "hello" }, writes);
    }

    [TestMethod]
    public void LocalCopyAndPasteNeverDuplicateReportedOrFilteredMouseInput()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello\x1b[?1000;1006h"u8);
        var writes = new List<string>();
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        int pastes = 0;
        view.PasteRequested += (_, args) => { pastes++; Assert.IsTrue(args.IsShiftPressed); };
        var point = new PointerPosition(1, 8);
        bool Press(NativeMethods.PointerButtons button, KeyModifiers mods = 0) =>
            view.PointerPressed(new(1, point, button, mods), () => { }, () => new PointerLease(() => { }));
        Assert.IsTrue(Press(Right));
        view.PointerUpdated(new(1, point, None, KeyModifiers.Shift), isRelease: true);
        Assert.IsTrue(Press(Left, KeyModifiers.Shift));
        var end = SelectionDrag.Extend(view);
        view.PointerUpdated(new(1, end), isRelease: true);
        Assert.IsTrue(Press(Right, KeyModifiers.Shift));
        Assert.IsTrue(view.PointerWheel(new(1, point, Right), -120, horizontal: false));
        view.PointerUpdated(new(1, point), isRelease: true);
        Assert.IsTrue(Press(Right, KeyModifiers.Shift));
        view.PointerUpdated(new(1, point), isRelease: true);
        Assert.IsTrue(view.PointerWheel(new(1, point), -120, horizontal: false));
        sink.Binding.Write("\x1b[?1006l"u8);
        Assert.IsTrue(Press(X1)); // Filtered legacy report.
        Assert.AreEqual(1, pastes);
        CollectionAssert.AreEqual(new[] { "hello" }, writes);
        CollectionAssert.AreEqual(new[] { (TerminalUserInputKind.Pointer, "\x1b[<2;1;1M"),
            (TerminalUserInputKind.Pointer, "\x1b[<6;1;1m"), (TerminalUserInputKind.Pointer, "\x1b[<65;1;1M") }, sink.Input);
    }

    [TestMethod]
    public void PlaygroundWritesOnlyForTheCurrentViewAndNeverReportsClipboardContents()
    {
        using var view = Open(out var sink);
        using var other = Open(out var otherSink);
        sink.Binding.Write("hello"u8);
        otherSink.Binding.Write("stale"u8);
        var writes = new List<string>();
        var notices = new List<string>();
        bool fail = false;
        var policy = new PlaygroundClipboard(() => view, text =>
        {
            if (fail) throw new InvalidOperationException("Private: " + text);
            writes.Add(text);
        }, notices.Add);
        view.ClipboardWriteRequested += policy.WriteRequested;
        other.ClipboardWriteRequested += policy.WriteRequested;
        layout.State = KeyboardState.LeftCtrl;
        Select(other);
        other.KeyDown(CopyKey);
        other.KeyUp(CopyKey);
        Assert.IsEmpty(writes);
        Assert.IsEmpty(notices);
        Select(view);
        Assert.IsTrue(view.KeyDown(CopyKey));
        view.KeyUp(CopyKey);
        CollectionAssert.AreEqual(new[] { "hello" }, writes);
        fail = true;
        Select(view);
        Assert.IsTrue(view.KeyDown(CopyKey));
        view.KeyUp(CopyKey);
        Assert.IsFalse(view.State.HasSelection);
        Assert.AreEqual(TerminalPhase.Live, view.State.Phase);
        Assert.IsEmpty(sink.Input);
        Assert.IsEmpty(otherSink.Input);
        CollectionAssert.AreEqual(new[] { "hello" }, writes);
        CollectionAssert.AreEqual(new[] { "Copied", "Copy failed" }, notices);
        view.KeyDown(CopyKey);
        Assert.AreEqual("\x03", sink.Bytes);
    }

    [TestMethod]
    public void NativeCopyFailureClaimsTheKeyAndPublishesFaultOutsideTheInputLock()
    {
        var writer = new NativeWriterFault();
        using var view = new SurfaceController(action => action(), measureViewport: writer.Measure,
            keyboardLayout: layout, pointerPlatform: new FakePointerPlatform()) { HasFocus = true, IsWindowActive = true };
        view.SetViewport(new(320, 200, 1, 1));
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("hello"u8);
        Select(view);
        view.ClipboardWriteRequested += (_, _) => Assert.Fail("Failed copy reached the host");
        int faults = 0;
        view.Faulted += (_, _) =>
        {
            Assert.IsTrue(Task.Run(() => view.State).Wait(TimeSpan.FromSeconds(2)));
            faults++;
        };
        layout.State = KeyboardState.LeftCtrl;
        writer.OverflowReplies();
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.AreEqual(1, faults);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void ReentrantFocusChangeCannotTurnAClaimedCopyRepeatIntoAnInterrupt()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello"u8);
        Select(view);
        layout.State = KeyboardState.LeftCtrl;
        int writes = 0;
        view.ClipboardWriteRequested += (_, _) =>
        {
            writes++;
            view.HasFocus = false;
            view.HasFocus = true;
        };
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.IsTrue(view.KeyDown(CopyKey with { WasDown = true }));
        Assert.IsTrue(view.CharacterReceived('\x03', CopyKey.ScanCode));
        Assert.IsTrue(view.KeyUp(CopyKey));
        Assert.AreEqual(1, writes);
        Assert.IsEmpty(sink.Input);
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.AreEqual("\x03", sink.Bytes);
    }

    [TestMethod]
    public void FilteredRightPressBeyondTheLegacyLimitNeverUsesClipboardActions()
    {
        using var view = Open(out var sink);
        var cell = view.State.CellSize;
        view.SetViewport(new(cell.WidthPx * 110, cell.HeightPx * 10, 1, 1));
        sink.Binding.Write("hello"u8);
        Select(view);
        sink.Binding.Write("\x1b[?1000h"u8);
        view.ClipboardWriteRequested += (_, _) => Assert.Fail("Filtered right press copied");
        view.PasteRequested += (_, _) => Assert.Fail("Filtered right press pasted");
        foreach (var (automatic, expected) in new[] { (false, "hello"), (true, "hello"), (false, "") })
        {
            view.CopyOnSelection = automatic;
            Assert.IsTrue(view.PointerPressed(new(1, new(cell.WidthPx * 95 + 1, 8), Right),
                () => { }, () => throw new AssertFailedException("Filtered press captured")));
            Assert.AreEqual(expected, view.ReadSelectedText());
            Assert.IsEmpty(sink.Input);
            if (automatic) view.ClearSelection();
        }
    }

    private static readonly KeyStroke CopyKey = new(VirtualKey.C, 0x2e);

    private static void Select(SurfaceController view, int columns = 5, int row = 0)
    {
        var cell = view.State.CellSize;
        double y = cell.HeightPx * (row + 0.5);
        Assert.IsTrue(view.PointerPressed(new(1, new(1, y), Left), () => view.HasFocus = true,
            () => new PointerLease(() => view.PointerCanceled(1))));
        var end = SelectionDrag.Extend(view, columns, row);
        Assert.IsTrue(view.PointerUpdated(new(1, end), isRelease: true));
    }

    [TestMethod]
    public void CopyClaimsThePhysicalPressBeforeCallingTheHostAndLeavesTheNextInterruptAlone()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello"u8);
        layout.State = KeyboardState.LeftCtrl;
        Select(view);
        var writes = new List<string>();
        view.ClipboardWriteRequested += (sender, args) =>
        {
            Assert.AreSame(view, sender);
            Assert.AreEqual(TerminalClipboardWriteOrigin.User, args.Origin);
            writes.Add(args.Text!);
            Assert.IsTrue(Task.Run(() => view.State).Wait(TimeSpan.FromSeconds(2)));
            Assert.IsTrue(view.KeyDown(CopyKey with { WasDown = true }));
        };
        foreach (bool retain in new[] { true, false })
        {
            layout.State = KeyboardState.LeftCtrl | (retain ? KeyboardState.RightShift : 0);
            Assert.IsTrue(view.KeyDown(CopyKey));
            Assert.AreEqual(retain, view.State.HasSelection);
            Assert.IsTrue(view.CharacterReceived('\x03', CopyKey.ScanCode));
            Assert.IsTrue(view.KeyDown(CopyKey with { WasDown = true, RepeatCount = 3 }));
            Assert.IsTrue(view.KeyUp(CopyKey));
        }
        CollectionAssert.AreEqual(new[] { "hello", "hello" }, writes);
        Assert.IsEmpty(sink.Input);
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.IsTrue(view.KeyUp(CopyKey));
        Assert.AreEqual((TerminalUserInputKind.Keyboard, "\x03"), sink.Input.Single());
    }
}
