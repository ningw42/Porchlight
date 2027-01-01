using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.System;
using Porchlight.Terminal.Playground;
using static Porchlight.Terminal.WinUI.NativeMethods.PointerButtons;

namespace Porchlight.Terminal.WinUI.Tests;

internal static class SelectionDrag
{
    internal static PointerPosition Extend(SurfaceController view, int row = 0)
    {
        var cell = view.State.CellSize;
        var end = new PointerPosition(5 * cell.WidthPx - 1, cell.HeightPx * (row + 0.5));
        Assert.IsTrue(view.PointerUpdated(new(1, end, Left), isRelease: false));
        return end;
    }
}

public partial class TerminalInputTests
{
    [TestMethod]
    public void Osc52PostsOnlyAWakeupAndOrdersProgramWritesAroundUserCopy()
    {
        var ui = new Queue<Action>();
        using var view = new SurfaceController(ui.Enqueue, keyboardLayout: layout, pointerPlatform: new FakePointerPlatform())
        {
            HasFocus = true, IsWindowActive = true
        };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        var writes = new List<(TerminalClipboardWriteOrigin, string?)>();
        var uiThread = Environment.CurrentManagedThreadId;
        view.ClipboardWriteRequested += (sender, args) =>
        {
            Assert.AreSame(view, sender);
            Assert.AreEqual(uiThread, Environment.CurrentManagedThreadId);
            writes.Add((args.Origin, args.Text));
        };
        Assert.IsFalse(view.AllowOsc52ClipboardWrite);
        sink.Binding.Write("hello\x1b]52;;QQ==\a"u8);
        view.AllowOsc52ClipboardWrite = true;
        ui.Dequeue()();
        Assert.IsEmpty(writes);
        Select(view);
        ui.Dequeue()();
        Task.Run(() => sink.Binding.Write("\x1b]52;;QQ==\a\x1b[6n"u8)).GetAwaiter().GetResult();
        Assert.AreEqual("\x1b[1;6R", sink.Replies);
        layout.State = KeyboardState.LeftCtrl;
        Assert.IsTrue(view.KeyDown(CopyKey));
        view.KeyUp(CopyKey);
        Assert.AreEqual((TerminalClipboardWriteOrigin.User, "hello"), writes.Single());
        sink.Binding.Write("\x1b]52;c;Qw==\x1b\\"u8);
        Assert.HasCount(1, writes);
        Assert.HasCount(1, ui);
        ui.Dequeue()();
        Assert.AreEqual((TerminalClipboardWriteOrigin.Program, "C"), writes[1]);
        sink.Binding.Write("\x1b]52;;QQ==\a\x1b]52;;\a"u8);
        ui.Dequeue()();
        Assert.HasCount(3, writes);
        Assert.AreEqual((TerminalClipboardWriteOrigin.Program, (string?)null), writes[2]);
        Assert.IsEmpty(sink.Input);
    }

    private SurfaceController OpenOsc52(out Queue<Action> ui)
    {
        ui = new();
        return new(ui.Enqueue, keyboardLayout: layout, pointerPlatform: new FakePointerPlatform())
        {
            HasFocus = true, IsWindowActive = true, AllowOsc52ClipboardWrite = true
        };
    }

    public enum Osc52Interruption { Permission, Handler, Focus, Deactivate, Hide, Cover, Reset, Ris, Eof, Detach, Fault, Dispose }

    [TestMethod]
    [DataRow(Osc52Interruption.Permission)]
    [DataRow(Osc52Interruption.Handler)]
    [DataRow(Osc52Interruption.Focus)]
    [DataRow(Osc52Interruption.Deactivate)]
    [DataRow(Osc52Interruption.Hide)]
    [DataRow(Osc52Interruption.Cover)]
    [DataRow(Osc52Interruption.Reset)]
    [DataRow(Osc52Interruption.Ris)]
    [DataRow(Osc52Interruption.Eof)]
    [DataRow(Osc52Interruption.Detach)]
    [DataRow(Osc52Interruption.Fault)]
    [DataRow(Osc52Interruption.Dispose)]
    public void Osc52RevocationDropsPendingAndPartialWritesEvenIfEligibilityReturns(Osc52Interruption interruption)
    {
        using var view = OpenOsc52(out var ui);
        List<string?> writes = [];
        void Record(object? sender, TerminalClipboardWriteRequestedEventArgs args) => writes.Add(args.Text);
        view.ClipboardWriteRequested += Record;
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        var source = sink.Binding;
        source.Write("hello\x1b]52;;QQ==\a"u8);
        Select(view);
        layout.State = KeyboardState.LeftCtrl;
        Assert.IsTrue(view.KeyDown(CopyKey));
        view.KeyUp(CopyKey);
        source.Write("\x1b]52;;Qw==\a\x1b]52;c;"u8);
        switch (interruption)
        {
            case Osc52Interruption.Permission: view.AllowOsc52ClipboardWrite = false; view.AllowOsc52ClipboardWrite = true; break;
            case Osc52Interruption.Handler: view.ClipboardWriteRequested -= Record; view.ClipboardWriteRequested += Record; break;
            case Osc52Interruption.Focus: view.HasFocus = false; view.HasFocus = true; break;
            case Osc52Interruption.Deactivate: view.IsWindowActive = false; view.IsWindowActive = true; break;
            case Osc52Interruption.Hide: view.IsHidden = true; view.IsHidden = false; break;
            case Osc52Interruption.Cover: view.IsInputEnabled = false; view.IsInputEnabled = true; break;
            case Osc52Interruption.Reset: source.Reset(); break;
            case Osc52Interruption.Ris: source.Write("\u001bc"u8); break;
            case Osc52Interruption.Eof: source.Complete(); break;
            case Osc52Interruption.Detach: source.Dispose(); break;
            case Osc52Interruption.Fault:
                var flood = System.Text.Encoding.ASCII.GetBytes("RA==\a" + string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
                Assert.ThrowsExactly<InvalidOperationException>(() => source.Write(flood));
                break;
            case Osc52Interruption.Dispose: view.Dispose(); break;
        }
        bool live = interruption is not (Osc52Interruption.Eof or Osc52Interruption.Detach or Osc52Interruption.Fault or Osc52Interruption.Dispose);
        if (live) source.Write("RA==\a"u8);
        while (ui.TryDequeue(out var dispatch)) dispatch();
        CollectionAssert.AreEqual(new[] { "hello" }, writes);
        if (!live) return;
        source.Write("\x1b]52;;RQ==\a"u8);
        ui.Dequeue()();
        CollectionAssert.AreEqual(new[] { "hello", "E" }, writes);
    }

    [TestMethod]
    public void Osc52NeedsAnInteractiveSourceAndTheSameRegistrationFromTheStart()
    {
        foreach (var mode in new TerminalInputMode?[] { null, TerminalInputMode.Disabled, TerminalInputMode.Win32WhenRequested })
        {
            using var view = OpenOsc52(out var ui);
            using var source = mode is null ? view.OpenReadOnly(TerminalStreamKind.Empty)
                : view.Connect(TerminalStreamKind.Empty, (_, b) => new ModeSink(b, () => mode.Value)).Binding;
            var writes = new List<string?>();
            source.Write("\x1b]52;;QQ==\a\x1b]52;"u8);
            view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text);
            source.Write(";Qg==\a"u8);
            ui.Dequeue()();
            Assert.IsEmpty(writes);
            source.Write("\x1b]52;;Qw==\a"u8);
            Assert.ThrowsExactly<InvalidOperationException>(() => view.ClipboardWriteRequested += (_, _) => Assert.Fail());
            ui.Dequeue()();
            if (mode == TerminalInputMode.Win32WhenRequested) Assert.AreEqual("C", writes.Single());
            else Assert.IsEmpty(writes);
        }
    }

    [TestMethod]
    public void Osc52RechecksAfterStateNotificationAndDeliversOutsideLocks()
    {
        using var view = OpenOsc52(out var ui);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        List<string?> writes = [];
        view.ClipboardWriteRequested += (_, args) =>
        {
            writes.Add(args.Text);
            Assert.IsTrue(Task.Run(() => sink.Binding.Write("\x1b]52;;Qg==\a"u8)).Wait(TimeSpan.FromSeconds(2)));
            view.Dispose();
        };
        void Revoke(object? sender, EventArgs args) => view.IsHidden = true;
        view.StateChanged += Revoke;
        sink.Binding.Write("\x1b]52;;QQ==\a"u8);
        ui.Dequeue()();
        Assert.IsEmpty(writes);
        view.StateChanged -= Revoke;
        view.IsHidden = false;
        sink.Binding.Write("\x1b]52;;Qw==\a"u8);
        while (ui.TryDequeue(out var dispatch)) dispatch();
        Assert.AreEqual("C", writes.Single());
    }

    [TestMethod]
    public void PlaygroundChecksCurrentViewAndPermissionAtTheFinalClipboardOperation()
    {
        using var view = OpenOsc52(out var ui);
        var source = view.Connect(TerminalStreamKind.Empty, (_, b) => new Specimen(b, TerminalInputMode.Vt));
        source.StartOsc52();
        object current = view;
        bool allowed = false, fail = false;
        List<string?> operations = [];
        List<string> notices = [];
        var host = new PlaygroundClipboard(() => current, () => allowed, text =>
        {
            if (fail) throw new InvalidOperationException("Private: " + text);
            operations.Add(text);
        }, () => operations.Add(null), notices.Add);
        view.ClipboardWriteRequested += host.WriteRequested;
        void Type(char key) => Assert.IsTrue(view.CharacterReceived(key, 0));
        Type('w');
        ui.Dequeue()(); // Host denied despite the view opt-in.
        allowed = true;
        Type('c');
        current = new object();
        ui.Dequeue()();
        current = view;
        Type('w');
        view.IsWindowActive = false;
        ui.Dequeue()();
        Assert.IsEmpty(operations);
        Assert.IsEmpty(notices);
        view.IsWindowActive = true;
        Type('w');
        ui.Dequeue()();
        Type('c');
        ui.Dequeue()();
        fail = true;
        Type('w');
        ui.Dequeue()();
        CollectionAssert.AreEqual(new string?[] { "Porchlight OSC 52", null }, operations);
        CollectionAssert.AreEqual(new[] { "Copied", "Cleared", "Copy failed" }, notices);
        Assert.AreEqual(0, source.ReplyBytes);
    }

    [TestMethod]
    public void PlaygroundDistinguishesAnEmptyProgramValueFromAClear()
    {
        // OSC 52 encodes a zero-length payload as clear. Exercise the distinct
        // explicit empty-text value at the host contract, not with a fake VT command.
        var current = new object();
        List<string?> operations = [];
        var host = new PlaygroundClipboard(() => current, () => true, operations.Add, () => operations.Add(null), _ => { });
        host.WriteRequested(current, new(TerminalClipboardWriteOrigin.Program, ""));
        host.WriteRequested(current, new(TerminalClipboardWriteOrigin.Program, null));
        CollectionAssert.AreEqual(new string?[] { "", null }, operations);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReentrantDispatchCannotOvertakeAStagedPointerCopy(bool rightClick)
    {
        using var view = new SurfaceController(action => action(), pointerPlatform: new FakePointerPlatform())
        {
            HasFocus = true, IsWindowActive = true, AllowOsc52ClipboardWrite = true, CopyOnSelection = !rightClick
        };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        List<string?> writes = [];
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text);
        sink.Binding.Write("hello"u8);
        void Pump() => sink.Binding.Write("\x1b]52;;Qw==\a"u8);
        if (rightClick)
        {
            Select(view);
            void OnClear(object? sender, EventArgs args)
            {
                view.StateChanged -= OnClear;
                Pump();
            }
            view.StateChanged += OnClear;
            Assert.IsTrue(view.PointerPressed(new(1, new(1, 8), Right), () => { }, () => null));
        }
        else
        {
            Assert.IsTrue(view.PointerPressed(new(1, new(1, 8), Left), () => { }, () => new PointerLease(Pump)));
            var end = SelectionDrag.Extend(view);
            Assert.IsTrue(view.PointerUpdated(new(1, end, LeftReleased: true), isRelease: true));
        }
        CollectionAssert.AreEqual(new[] { "hello", "C" }, writes);
    }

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
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("disabled").Status);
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
        Assert.AreEqual(TerminalPasteStatus.Ineligible, requests[0].TryPaste("late claim").Status);
        Assert.AreEqual(TerminalPasteStatus.Empty, requests[1].TryPaste("").Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, requests[1].TryPaste("already consumed").Status);
        view.PasteRequested -= Handle;
        view.PasteRequested += Handle;
        Assert.AreEqual(TerminalPasteStatus.Ineligible, requests[2].TryPaste("stale").Status);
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
        Assert.AreEqual(TerminalPasteStatus.Empty, requests[0].TryPaste("").Status);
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
        Assert.AreEqual(TerminalPasteStatus.Sent, requests[2].TryPaste("pasted").Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, requests[1].TryPaste("lost focus").Status);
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
        var policy = new PlaygroundClipboard(() => view, () => false, text =>
        {
            if (fail) throw new InvalidOperationException("Private: " + text);
            writes.Add(text);
        }, () => Assert.Fail("User copy cleared the clipboard"), notices.Add);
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

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LocalChordSurvivesExitUntilLastButtonIsUp(bool startWithSelection)
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello\x1b[?1003;1006h"u8);
        var point = new PointerPosition(1, 8);
        var writes = new List<string>();
        int pastes = 0;
        view.CopyOnSelection = true;
        view.ClipboardWriteRequested += (_, args) => writes.Add(args.Text!);
        view.PasteRequested += (_, _) => pastes++;
        void Begin()
        {
            Assert.IsTrue(view.PointerPressed(new(1, point, startWithSelection ? Left : Right, KeyModifiers.Shift),
                () => { }, () => new PointerLease(() => view.PointerCanceled(1))));
            if (!startWithSelection) return;
            var end = SelectionDrag.Extend(view);
            view.PointerUpdated(new(1, end, Left | Right), isRelease: false);
            view.PointerUpdated(new(1, end, Right, LeftReleased: true), isRelease: false);
        }
        Begin();
        view.PointerExited(1);
        view.PointerEntered(new(1, point, Right));
        view.PointerCanceled(1, captureLost: true); // A delayed capture loss is not a button-up.
        view.PointerUpdated(new(1, point, Right), isRelease: false);
        Assert.IsTrue(view.PointerWheel(new(1, point, Right), -120, horizontal: false));
        Assert.IsEmpty(sink.Input);
        view.PointerUpdated(new(1, point), isRelease: true);
        Assert.IsTrue(view.PointerWheel(new(1, point), -120, horizontal: false));
        Begin();
        view.PointerExited(1);
        view.PointerEntered(new(1, point)); // Last button released outside, no move before wheel.
        Assert.IsTrue(view.PointerWheel(new(1, point), -120, horizontal: false));
        Begin();
        view.PointerCanceled(1);
        Assert.IsTrue(view.PointerWheel(new(1, point), -120, horizontal: false));
        Assert.AreEqual(startWithSelection ? 0 : 3, pastes);
        CollectionAssert.AreEqual(startWithSelection ? new[] { "hello", "hello", "hello" } : Array.Empty<string>(), writes);
        CollectionAssert.AreEqual(Enumerable.Repeat((TerminalUserInputKind.Pointer, "\x1b[<65;1;1M"), 3).ToArray(), sink.Input);
    }

    [TestMethod]
    public void SecondaryClickCannotClearForPasteOnAnEndedWritableConnection()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("hello"u8);
        Select(view);
        sink.Binding.Complete();
        view.CopyOnSelection = true;
        view.PasteRequested += (_, _) => Assert.Fail("Ended screen requested paste");
        Assert.IsFalse(view.PointerPressed(new(1, new(1, 8), Right), () => { }, () => throw new AssertFailedException()));
        Assert.AreEqual("hello", view.ReadSelectedText());
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(TerminalPasteTrigger.Keyboard)]
    [DataRow(TerminalPasteTrigger.SecondaryClick)]
    public void PasteIsDeliveredBeforeScrollNotificationCanRevokeItsHandler(TerminalPasteTrigger trigger)
    {
        using var view = new SurfaceController(action => action(), keyboardLayout: layout, pointerPlatform: new FakePointerPlatform())
        {
            HasFocus = true, IsWindowActive = true
        };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write(System.Text.Encoding.UTF8.GetBytes(new string('\n', 80)));
        view.ScrollToTop();
        Assert.IsFalse(view.State.Scrollbar.IsPinnedToBottom);
        TerminalPasteRequestedEventArgs? ticket = null;
        void Claim(object? sender, TerminalPasteRequestedEventArgs args)
        {
            ticket = args;
            args.Handled = true;
        }
        view.PasteRequested += Claim;
        layout.State = KeyboardState.LeftCtrl;
        if (trigger == TerminalPasteTrigger.Keyboard) view.KeyDown(new(VirtualKey.V, 0x2f));
        else view.PointerPressed(new(1, new(1, 8), Right), () => { }, () => throw new AssertFailedException());
        Assert.IsNotNull(ticket);
        Assert.AreEqual(trigger, ticket.Trigger);
        bool revoked = false;
        view.StateChanged += (_, _) =>
        {
            if (revoked) return;
            revoked = true;
            view.PasteRequested -= Claim;
            view.IsHidden = true;
            Assert.AreEqual((TerminalUserInputKind.Paste, "paste"), sink.Input.Single());
        };
        Assert.AreEqual(TerminalPasteStatus.Sent, ticket.TryPaste("paste").Status);
        Assert.IsTrue(revoked);
        Assert.HasCount(1, sink.Input);
    }

    [TestMethod]
    public void RemovingTheReadOnlyWriterKeepsTheClaimOnlyUntilRelease()
    {
        using var view = Open(out var sink, TerminalInputMode.Disabled);
        sink.Binding.Write("hello"u8);
        Select(view);
        layout.State = KeyboardState.LeftCtrl;
        void Remove(object? sender, TerminalClipboardWriteRequestedEventArgs args)
        {
            Assert.AreEqual("hello", args.Text);
            view.ClipboardWriteRequested -= Remove;
        }
        view.ClipboardWriteRequested += Remove;
        Assert.IsTrue(view.KeyDown(CopyKey));
        Assert.IsTrue(view.KeyDown(CopyKey with { WasDown = true }));
        Assert.IsTrue(view.CharacterReceived('\x03', CopyKey.ScanCode));
        Assert.IsTrue(view.KeyUp(CopyKey));
        var probes = layout.ProbeCount;
        Assert.IsFalse(view.KeyDown(CopyKey));
        Assert.IsFalse(view.KeyUp(CopyKey));
        Assert.AreEqual(probes, layout.ProbeCount);
        Assert.IsEmpty(sink.Input);
    }

    private static readonly KeyStroke CopyKey = new(VirtualKey.C, 0x2e);

    private static void Select(SurfaceController view, int row = 0)
    {
        var cell = view.State.CellSize;
        double y = cell.HeightPx * (row + 0.5);
        Assert.IsTrue(view.PointerPressed(new(1, new(1, y), Left), () => view.HasFocus = true,
            () => new PointerLease(() => view.PointerCanceled(1))));
        var end = SelectionDrag.Extend(view, row);
        Assert.IsTrue(view.PointerUpdated(new(1, end, LeftReleased: true), isRelease: true));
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
