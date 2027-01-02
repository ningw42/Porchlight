using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.System;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public partial class TerminalInputTests
{
    [TestMethod]
    public void ToolbarPasteRequiresALiveVisibleDestinationButNotKeyboardFocus()
    {
        var display = new HeadlessPresentation();
        using var view = new SurfaceController(_ => { }, display);
        var sink = view.Connect(TerminalStreamKind.VtRepaint, (_, binding) => new Sink(binding));
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("unmeasured").Status);
        view.SetViewport(new(320, 200, 1, 1));
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("priming").Status);
        sink.Binding.CommitInitialVt();
        sink.Binding.Write("\x1b[?2004h\x1b[6n"u8);
        Assert.AreEqual(TerminalPasteStatus.Empty, view.TryPaste("").Status);
        Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("字").Status);
        view.IsHidden = true;
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("hidden").Status);
        view.IsHidden = false;
        view.IsInputEnabled = false;
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("covered").Status);
        view.IsInputEnabled = true;
        var pending = view.TryPaste("\x1b[201~").Confirmation;
        Assert.IsNotNull(pending);
        view.SetViewport(null);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("unloaded").Status);
        view.SetViewport(new(320, 200, 1, 1));
        Assert.AreEqual(TerminalPasteStatus.Ineligible, pending.TryConfirm().Status);
        sink.Binding.Complete();
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("ended").Status);
        Assert.AreEqual((TerminalUserInputKind.Paste, "\x1b[200~字\x1b[201~"), sink.Input.Single());
        Assert.AreEqual("\x1b[1;1R", sink.Replies);
        Assert.ThrowsExactly<ArgumentNullException>(() => view.TryPaste(null!));
        view.Dispose();
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("late").Status);
    }

    [TestMethod]
    public void RejectedPasteConsumesTheTicketButCanBeApprovedOnceAfterMovingFocus()
    {
        using var view = Open(out var sink);
        sink.Binding.Write(Encoding.UTF8.GetBytes(new string('\n', 80) + "\x1b[?2004h"));
        view.ScrollToTop();
        var ticket = Request(view);
        sink.Binding.Write("\x1b[?2004l"u8);
        var result = ticket.TryPaste("a\r\nb");
        Assert.AreEqual(TerminalPasteStatus.Unsafe, result.Status);
        Assert.IsNotNull(result.Confirmation);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, ticket.TryPaste("retry").Status);
        Assert.IsEmpty(sink.Input);
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);

        view.HasFocus = false;
        sink.Binding.Write("\x1b[?2004h"u8);
        Assert.AreEqual(TerminalPasteStatus.Sent, result.Confirmation.TryConfirm().Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, result.Confirmation.TryConfirm().Status);
        Assert.IsTrue(view.State.Scrollbar.IsPinnedToBottom);
        Assert.AreEqual((TerminalUserInputKind.Paste, "\x1b[200~a\nb\x1b[201~"), sink.Input.Single());
    }

    [TestMethod]
    public void OnlyTheLatestUndismissedConfirmationCanSend()
    {
        using var view = Open(out var sink);
        var first = view.TryPaste("first\n").Confirmation!;
        var next = view.TryPaste("next\n").Confirmation!;
        Assert.AreEqual(TerminalPasteStatus.Ineligible, first.TryConfirm().Status);
        first.Dismiss();
        Assert.AreEqual(TerminalPasteStatus.Sent, next.TryConfirm().Status);
        var dismissed = view.TryPaste("dismissed\n").Confirmation!;
        dismissed.Dismiss();
        Assert.AreEqual(TerminalPasteStatus.Ineligible, dismissed.TryConfirm().Status);
        Assert.AreEqual((TerminalUserInputKind.Paste, "next\r"), sink.Input.Single());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("old")]
    public void SplitTerminalResetRevokesPasteWithoutWaitingForDispatcher(string text)
    {
        using var view = Open(out var sink);
        var request = Request(view);
        var decision = view.TryPaste("old\n").Confirmation!;
        sink.Binding.Write("\x1b"u8);
        sink.Binding.Write("c"u8);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, request.TryPaste(text).Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, decision.TryConfirm().Status);
        Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("new").Status);
        Assert.AreEqual((TerminalUserInputKind.Paste, "new"), sink.Input.Single());
    }

    private readonly FakeKeyboardLayout layout = new();
    private SurfaceController Open(out Sink sink, TerminalInputMode mode = TerminalInputMode.Vt)
    {
        var view = new SurfaceController(_ => { }, keyboardLayout: layout, pointerPlatform: new FakePointerPlatform())
        {
            HasFocus = true, IsWindowActive = true
        };
        sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new ModeSink(b, () => mode));
        return view;
    }

    [TestMethod]
    public void DefaultSinkIsInteractiveVtEvenWhenConPtyRequestsWin32()
    {
        using var view = new SurfaceController(_ => { }, keyboardLayout: layout) { HasFocus = true, IsWindowActive = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("\x1b[?9001h"u8);
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Up, 0x48, true)));
        Assert.AreEqual("\x1b[A", sink.Input.Single().Bytes);
    }

    [TestMethod]
    public void ConnectReadsTransportCapabilityOnceOutsideTheControllerLock()
    {
        using var view = new SurfaceController(_ => { }, keyboardLayout: layout) { HasFocus = true, IsWindowActive = true };
        int reads = 0;
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new ModeSink(b, () =>
        {
            Assert.IsTrue(Task.Run(() => view.State).Wait(TimeSpan.FromSeconds(2)));
            Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("not published").Status);
            ++reads;
            return TerminalInputMode.Win32WhenRequested;
        }));
        Assert.AreEqual(1, reads);
        sink.Binding.Write("\x1b[?9001h"u8);
        view.KeyDown(new(VirtualKey.Up, 0x48, true));
        view.KeyUp(new(VirtualKey.Up, 0x48, true));
        Assert.AreEqual("\x1b[38;72;0;1;256;1_\x1b[38;72;0;0;256;1_", sink.Bytes);
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ReadOnlyAndDisabledConnectionsRejectAllUserInput(bool readOnly)
    {
        using var view = new SurfaceController(_ => { }, keyboardLayout: layout) { HasFocus = true, IsWindowActive = true };
        using var binding = readOnly ? view.OpenReadOnly(TerminalStreamKind.Empty)
            : view.Connect(TerminalStreamKind.Empty, (_, b) => new ModeSink(b, () => TerminalInputMode.Disabled)).Binding;
        binding.Write("\x1b[?9001h"u8);
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Tab, 15)));
        Assert.IsFalse(view.CharacterReceived('a', 0));
        Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("disabled").Status);
    }

    [TestMethod]
    public void ShiftedCommandTextFollowsProtocolPrecedenceOverConPty()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.LeftShift;
        layout.Set(VirtualKey.Number1, "1", "!", "");
        KeyStroke one = new(VirtualKey.Number1, 2);
        view.KeyDown(one);
        sink.Binding.Write("\x1b[?9001h"u8);
        view.KeyDown(one);
        sink.Binding.Write("\x1b[>4;2m"u8);
        view.KeyDown(one);
        sink.Binding.Write("\x1b[>31u"u8);
        view.KeyDown(one);
        Assert.AreEqual("\x1b[33;5u\x1b[49;2;0;1;24;1_\x1b[27;6;33~\x1b[49:33;6u", sink.Bytes);
    }

    [TestMethod]
    [DataRow("ф", "Ф", "\x1b[1092:1060:97;6u")]
    [DataRow("😀", "Ф", "\x1b[128512:1060:97;6u")]
    [DataRow("a", "🙂", "\x1b[97:128578;6u")]
    public void KittyReportsLayoutScalarsAndThePhysicalBaseKey(string plain, string shifted, string expected)
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>31u"u8);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightShift;
        layout.Set(VirtualKey.A, plain, shifted, "\x01");
        Assert.IsTrue(view.KeyDown(new(VirtualKey.A, 0x1e)));
        Assert.AreEqual(expected, sink.Bytes);
    }

    [TestMethod]
    public void KittyFlagsSelectAlternatesEventsAndAssociatedTextOverModifyOtherKeys()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h\x1b[>4;2m"u8);
        KeyStroke one = new(VirtualKey.Number1, 2);
        const int reportEvents = 2, reportAlternates = 4, reportAll = 8, reportAssociated = 16;
        for (int flags = 1; flags <= 31; ++flags)
        {
            sink.Binding.Write(Encoding.ASCII.GetBytes($"\x1b[>{flags}u"));
            layout.State = KeyboardState.LeftCtrl | KeyboardState.LeftShift;
            view.KeyDown(one with { RepeatCount = 2 });
            view.KeyUp(one);
            layout.State = KeyboardState.LeftShift;
            view.KeyDown(new(VirtualKey.A, 0x1e));
            view.CharacterReceived('A', 0x1e);
            string chord = (flags & reportAlternates) != 0 ? "\x1b[49:33;6" : "\x1b[49;6";
            string events = (flags & reportEvents) != 0 ? ":2u\x1b[49;6:3u" : "u";
            string letter = (flags & reportAlternates) != 0 ? "\x1b[97:65;2" : "\x1b[97;2";
            string text = (flags & reportAll) == 0 ? "A" : letter + ((flags & reportAssociated) != 0 ? ";65u" : "u");
            Assert.AreEqual(chord + "u" + chord + events + text, sink.Bytes, $"Kitty flags {flags}");
            sink.Input.Clear();
            sink.Binding.Write("\x1b[<u"u8);
        }
    }

    [TestMethod]
    public void ShiftOnlyConsumesLayoutChangesNotSpaceEnterTabOrCommands()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>5u"u8);
        layout.State = KeyboardState.RightShift;
        view.KeyDown(new(VirtualKey.Space, 0x39));
        view.CharacterReceived(' ', 0x39);
        view.KeyDown(new(VirtualKey.Enter, 0x1c));
        view.KeyDown(new(VirtualKey.Tab, 0x0f));
        view.KeyDown(new(VirtualKey.Up, 0x48, true));
        view.KeyDown(new(VirtualKey.Number1, 2));
        view.CharacterReceived('!', 2);
        layout.State |= KeyboardState.LeftCtrl;
        view.KeyDown(new(VirtualKey.A, 0x1e));
        Assert.AreEqual("\x1b[32;2u\x1b[13;2u\x1b[9;2u\x1b[1;2A!\x1b[97:65;6u", sink.Bytes);
    }

    [TestMethod]
    public void KeypadDefersUntilCommitEvenWhenApplicationModeChanges()
    {
        using var view = Open(out var sink);
        layout.State = KeyboardState.NumLock;
        sink.Binding.Write("\x1b[?66h\x1b[?1035l"u8);
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Decimal, 0x53)));
        Assert.IsEmpty(sink.Input);
        sink.Binding.Write("\x1b[?1035h"u8);
        view.CharacterReceived('٫', 0x53);
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Add, 0x4e)));
        sink.Binding.Write("\x1b[?1035l"u8);
        view.CharacterReceived('+', 0x4e);
        Assert.AreEqual("٫\x1bOk", sink.Bytes);
    }

    [TestMethod]
    [DataRow("\x1b[?9001h", "\x1b[97;79;0;1;2;1_\x1b[97;79;0;0;2;1_", 0)]
    [DataRow("\x1b[>4;2m", "1", 0x38)]
    [DataRow("\x1b[>3u", "\x1b[57400;3u\x1b[57400;3:3u", 0x38)]
    [DataRow("\x1b[?9001h\x1b[>4;2m\x1b[>3u", "\x1b[57400;3u\x1b[57400;3:3u", 0)]
    public void EnhancedProtocolsSendAltNumpadPhysicallyWithoutASecondCommit(string modes, string expected, int scan)
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write(Encoding.ASCII.GetBytes(modes));
        layout.State = KeyboardState.LeftAlt;
        KeyStroke alt = new(VirtualKey.Menu, 0x38);
        view.KeyDown(alt);
        sink.Input.Clear();
        KeyStroke one = new(VirtualKey.NumberPad1, 0x4f);
        Assert.IsTrue(view.KeyDown(one));
        view.KeyUp(one);
        Assert.AreEqual(expected, sink.Bytes);
        layout.State = 0;
        view.KeyUp(alt);
        sink.Input.Clear();
        view.CharacterReceived('A', (byte)scan);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(0x38)]
    public void VtSinkDefersAltNumpadDespiteMode9001AndNeverReleasesTheDigit(int scan)
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[?9001h"u8);
        layout.State = KeyboardState.LeftAlt | KeyboardState.NumLock;
        KeyStroke one = new(VirtualKey.NumberPad1, 0x4f);
        Assert.IsTrue(view.KeyDown(one));
        sink.Binding.Write("\x1b[>3u"u8);
        view.KeyUp(one);
        Assert.IsEmpty(sink.Input);
        sink.Binding.Write("\x1b[<u"u8);
        layout.State = 0;
        view.CharacterReceived('\ud83d', (byte)scan);
        view.CharacterReceived('\ude00', (byte)scan);
        Assert.AreEqual("😀", sink.Bytes);
    }

    [TestMethod]
    [DataRow("\x1b[>10u", "\x1b[97u", "\x1b[97;1:2u", "\x1b[97;2:3u")]
    [DataRow("\x1b[?9001h", "\x1b[65;30;97;1;0;1_", "\x1b[65;30;97;1;0;1_", "\x1b[65;30;97;0;16;1_")]
    public void DeferredRepeatsDoNotLoseTheReleaseBeforeTheLastCharacter(string modes, string down, string repeat, string up)
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write(Encoding.ASCII.GetBytes(modes));
        KeyStroke a = new(VirtualKey.A, 0x1e, RepeatCount: 2);
        Assert.IsFalse(view.KeyDown(a));
        view.CharacterReceived('a', 0x1e, repeatCount: 2);
        Assert.IsFalse(view.KeyDown(a with { WasDown = true }));
        view.CharacterReceived('a', 0x1e, repeatCount: 2);
        layout.State = KeyboardState.LeftShift;
        Assert.IsFalse(view.KeyDown(a with { WasDown = true }));
        Assert.IsTrue(view.KeyUp(a));
        Assert.IsFalse(view.CharacterReceived('A', 0x1e));
        Assert.AreEqual(down + repeat + repeat + repeat + up, sink.Bytes);
    }

    [TestMethod]
    [DataRow("\x1b[>10u", "\x1b[97u\x1b[97;1:3u")]
    [DataRow("\x1b[?8l\x1b[>10u", "\x1b[97u\x1b[97;1:3u")]
    [DataRow("\x1b[?8l\x1b[?9001h", "\x1b[65;30;97;1;0;1_\x1b[65;30;97;0;0;1_")]
    public void RepeatBeforeTheFirstCharacterPreservesThePressAndRelease(string modes, string expected)
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write(Encoding.ASCII.GetBytes(modes));
        KeyStroke a = new(VirtualKey.A, 0x1e);
        Assert.IsFalse(view.KeyDown(a));
        Assert.IsFalse(view.KeyDown(a with { WasDown = true }));
        view.CharacterReceived('a', 0x1e);
        view.KeyUp(a);
        Assert.AreEqual(expected, sink.Bytes);
    }

    [TestMethod]
    public void DecarmSuppressesImmediateAndDeferredRepeatsButKeepsReleasesAndScrollback()
    {
        using var view = Open(out var sink);
        sink.Binding.Write(Encoding.ASCII.GetBytes(new string('\n', 80) + "\x1b[?8l\x1b[>10u"));
        KeyStroke a = new(VirtualKey.A, 0x1e, RepeatCount: 3);
        KeyStroke up = new(VirtualKey.Up, 0x48, true, 3);
        view.KeyDown(up);
        view.KeyDown(a);
        view.CharacterReceived('a', 0x1e, repeatCount: 3);
        Assert.AreEqual("\x1b[1;1:1A\x1b[97u", sink.Bytes);
        view.ScrollToTop();
        view.KeyDown(up with { WasDown = true });
        view.KeyDown(a with { WasDown = true });
        view.CharacterReceived('a', 0x1e, repeatCount: 3);
        view.KeyUp(a);
        view.KeyUp(up);
        Assert.AreEqual("\x1b[1;1:1A\x1b[97u\x1b[97;1:3u\x1b[1;1:3A", sink.Bytes);
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
        sink.Binding.Write("\x1b[?8h"u8);
        sink.Input.Clear();
        view.KeyDown(up with { RepeatCount = 1 });
        view.KeyDown(up with { WasDown = true, RepeatCount = 2 });
        Assert.AreEqual("\x1b[1;1:1A\x1b[1;1:2A\x1b[1;1:2A", sink.Bytes);
        Assert.IsTrue(view.State.Scrollbar.IsPinnedToBottom);
    }

    [TestMethod]
    public void KeyUpDiscardsAnIncompleteSurrogateBeforeTheSameKeyIsPressedAgain()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        view.CharacterReceived('\ud83d', 0x1e);
        view.KeyUp(a);
        view.KeyDown(a);
        view.CharacterReceived('\ude00', 0x1e);
        view.KeyUp(a);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow("\x1b[>31u", "\x1b[57441;2uÉ")]
    [DataRow("\x1b[>4;2m", "É")]
    [DataRow("\x1b[?9001h", "\x1b[16;42;0;1;16;1_\x1b[69;18;201;1;16;1_\x1b[69;18;201;0;16;1_")]
    public void ShiftBetweenDeadKeyAndCommitKeepsComposedText(string modes, string expected)
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write(Encoding.ASCII.GetBytes(modes));
        KeyStroke quote = new(FakeKeyboardLayout.OemQuote, 0x28);
        Assert.IsFalse(view.KeyDown(quote));
        view.KeyUp(quote);
        layout.State = KeyboardState.LeftShift;
        view.KeyDown(new(VirtualKey.Shift, 0x2a));
        KeyStroke e = new(VirtualKey.E, 0x12);
        Assert.IsFalse(view.KeyDown(e));
        view.CharacterReceived('É', 0x12);
        view.KeyUp(e);
        Assert.AreEqual(expected, sink.Bytes);
    }

    [TestMethod]
    [DataRow("\x1b[>10u", "'\x1b[120u\x1b[120;1:3u")]
    [DataRow("\x1b[?9001h", "\x1b[88;45;39;1;0;1_\x1b[88;45;120;1;0;1_\x1b[88;45;120;0;0;1_")]
    public void FailedDeadKeyFlushesTheAccentButReportsOnlyOnePhysicalPair(string modes, string expected)
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write(Encoding.ASCII.GetBytes(modes));
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        KeyStroke quote = new(FakeKeyboardLayout.OemQuote, 0x28);
        Assert.IsFalse(view.KeyDown(quote));
        view.KeyUp(quote);
        layout.State = 0;
        KeyStroke x = new(VirtualKey.X, 0x2d);
        view.KeyDown(x);
        view.CharacterReceived('\'', 0x2d);
        view.CharacterReceived('x', 0x2d);
        view.KeyUp(x);
        Assert.AreEqual(expected, sink.Bytes);
    }

    [TestMethod]
    [DataRow("", "@")]
    [DataRow("\x1b[>4;2m", "@")]
    [DataRow("\x1b[>8u", "\x1b[113;7u")]
    [DataRow("\x1b[?9001h", "\x1b[81;16;64;1;9;1_")]
    public void AltGrPreservesRawModifiersOnlyForKittyAndWin32(string modes, string expected)
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        layout.Set(VirtualKey.Q, "q", "q", "@", altGrNoShift: "@");
        sink.Binding.Write(Encoding.ASCII.GetBytes(modes));
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Q, 0x10)));
        view.CharacterReceived('@', 0x10);
        Assert.AreEqual(expected, sink.Bytes);
    }

    [TestMethod]
    public void FourthLevelAltGrConsumesOnlyTheShiftThatChangedTheText()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>5u"u8);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt | KeyboardState.RightShift;
        layout.Set(VirtualKey.E, "e", "E", "€", altGrNoShift: "ę");
        Assert.IsFalse(view.KeyDown(new(VirtualKey.E, 0x12)));
        view.CharacterReceived('€', 0x12);
        layout.Set(VirtualKey.Q, "q", "Q", "@", altGrNoShift: "@");
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Q, 0x10)));
        view.CharacterReceived('@', 0x10);
        Assert.AreEqual("€\x1b[113:64;8u", sink.Bytes);
    }

    [TestMethod]
    public void ControlTextAndExtraModifierSidesDoNotTriggerAltGr()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        layout.Set(VirtualKey.A, "a", "a", "\x01");
        Assert.IsTrue(view.KeyDown(new(VirtualKey.A, 0x1e)));
        layout.Set(VirtualKey.Q, "q", "q", "@", altGrNoShift: "@");
        layout.State |= KeyboardState.LeftAlt;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Q, 0x10)));
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt | KeyboardState.RightCtrl;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Q, 0x10)));
        Assert.AreEqual("\x1b[65;30;1;1;9;1_\x1b[81;16;64;1;9;1_\x1b[81;16;64;1;5;1_", sink.Bytes);
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetKeyboardState(ReadOnlySpan<byte> state);

    [TestMethod]
    public Task Win32PreservesUnsidedModifiersWithoutLosingRightSides() => Task.Factory.StartNew(() =>
    {
        // SetKeyboardState affects only this disposable thread's input queue.
        // No window, injected keystrokes, physical keyboard or US layout needed.
        using var view = new SurfaceController(_ => { }) { HasFocus = true, IsWindowActive = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new ModeSink(b, () => TerminalInputMode.Win32WhenRequested));
        sink.Binding.Write("\x1b[?9001h"u8);
        KeyStroke up = new(VirtualKey.Up, 0x48, true);
        var state = new byte[256];
        state[(int)VirtualKey.Shift] = state[(int)VirtualKey.Control] = state[(int)VirtualKey.Menu] = 0x80;
        Assert.AreNotEqual(0, SetKeyboardState(state));
        view.KeyDown(up);
        state[(int)VirtualKey.RightShift] = state[(int)VirtualKey.RightControl] = state[(int)VirtualKey.RightMenu] = 0x80;
        Assert.AreNotEqual(0, SetKeyboardState(state));
        view.KeyUp(up);
        Assert.AreEqual("\x1b[38;72;0;1;282;1_\x1b[38;72;0;0;277;1_", sink.Bytes);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [TestMethod]
    public void Win32PreservesControlUnitsAndSamplesSidesAndLocksAgainOnRelease()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        layout.State = KeyboardState.LeftShift | KeyboardState.RightShift | KeyboardState.LeftCtrl | KeyboardState.RightCtrl
            | KeyboardState.LeftAlt | KeyboardState.RightAlt | KeyboardState.CapsLock | KeyboardState.NumLock;
        layout.Set(VirtualKey.A, "a", "aa", "\x01", noShift: "A");
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        layout.State = KeyboardState.LeftAlt | KeyboardState.LeftCtrl | KeyboardState.CapsLock | KeyboardState.NumLock;
        view.KeyUp(a);
        Assert.AreEqual("\x1b[65;30;1;1;181;1_\x1b[65;30;1;0;170;1_", sink.Bytes);
    }

    [TestMethod]
    public void LegacyBackspaceAndAltHonorTerminalModesAndFullLayoutText()
    {
        using var view = Open(out var sink);
        KeyStroke back = new(VirtualKey.Back, 0x0e);
        view.KeyDown(back);
        layout.State = KeyboardState.LeftAlt;
        layout.Set(VirtualKey.A, "a", "ab", "ab");
        view.KeyDown(new(VirtualKey.A, 0x1e));
        sink.Binding.Write("\x1b[?67h\x1b[?1036l"u8);
        view.KeyDown(new(VirtualKey.A, 0x1e));
        layout.State = 0;
        view.KeyDown(back);
        Assert.AreEqual("\x7f\u001babab\b", sink.Bytes);
    }

    [TestMethod]
    public void AltShiftUsesShiftAndCapsTextInsteadOfTheActualCommandCharacter()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>5u"u8);
        layout.State = KeyboardState.LeftAlt | KeyboardState.LeftShift;
        layout.Set(VirtualKey.Number1, "1", "!", "");
        view.KeyDown(new(VirtualKey.Number1, 2));
        layout.State |= KeyboardState.CapsLock;
        layout.Set(VirtualKey.A, "ф", "ф", "", noShift: "Ф");
        view.KeyDown(new(VirtualKey.A, 0x1e));
        Assert.AreEqual("\x1b[49:33;4u\x1b[1092::97;68u", sink.Bytes);
    }

    [TestMethod]
    public void SystemChordsRetireTrackedPressesWithoutOrphanReleases()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        foreach (var vk in new[] { (VirtualKey)0xe5, (VirtualKey)0xe7, VirtualKey.LeftWindows, VirtualKey.RightWindows })
        {
            KeyStroke a = new(VirtualKey.A, 0x1e);
            view.KeyDown(a);
            view.CharacterReceived('a', 0x1e);
            Assert.IsFalse(view.KeyDown(a with { Key = vk, WasDown = true }));
            Assert.IsFalse(view.KeyUp(a));
        }
        layout.State = KeyboardState.RightSuper;
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Tab, 0x0f)));
        Assert.HasCount(4, sink.Input);
        layout.State = KeyboardState.RightAlt | KeyboardState.LeftShift;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.F4, 0x3e)));
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Space, 0x39)));
    }

    [TestMethod]
    public void AltWithANavigationVkIsNotNumericComposition()
    {
        using var view = Open(out var sink);
        layout.State = KeyboardState.LeftAlt | KeyboardState.NumLock;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Up, 0x48)));
        Assert.AreEqual("\x1b[1;3A", sink.Bytes);
    }

    [TestMethod]
    public void OnlyTheNextPrintablePressInheritsDeadKeyComposition()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>10u"u8);
        KeyStroke quote = new(FakeKeyboardLayout.OemQuote, 0x28);
        view.KeyDown(quote);
        view.KeyUp(quote);
        view.KeyDown(new(VirtualKey.E, 0x12));
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('a', 0x1e);
        view.CharacterReceived('é', 0x12);
        Assert.AreEqual("\x1b[97ué", sink.Bytes);
    }

    [TestMethod]
    public void ARepeatCannotChangeTheWin32PressCharacter()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        view.CharacterReceived('a', 0x1e);
        layout.State = KeyboardState.LeftShift;
        view.KeyDown(a with { WasDown = true });
        view.CharacterReceived('A', 0x1e);
        view.KeyUp(a);
        Assert.AreEqual("\x1b[65;30;97;1;0;1_\x1b[65;30;65;1;16;1_\x1b[65;30;97;0;16;1_", sink.Bytes);
    }

    [TestMethod]
    public void ARepeatCannotCreateAReleaseAcrossFocusLoss()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        layout.State = KeyboardState.LeftShift;
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        view.CharacterReceived('A', 0x1e);
        view.HasFocus = false;
        view.HasFocus = true;
        sink.Input.Clear();
        view.KeyDown(a with { WasDown = true });
        view.CharacterReceived('A', 0x1e);
        view.KeyUp(a);
        Assert.AreEqual("\x1b[65;30;65;1;16;1_", sink.Bytes);
    }

    [TestMethod]
    public void KittyReleasesUseLiveModifiersAfterLayoutConsumedShiftOrAltGr()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>10u"u8);
        KeyStroke a = new(VirtualKey.A, 0x1e);
        layout.State = KeyboardState.RightShift;
        view.KeyDown(a);
        view.CharacterReceived('A', 0x1e);
        layout.State |= KeyboardState.LeftCtrl;
        view.KeyUp(a);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        layout.Set(VirtualKey.Q, "q", "q", "@", altGrNoShift: "@");
        KeyStroke q = new(VirtualKey.Q, 0x10);
        view.KeyDown(q);
        view.CharacterReceived('@', 0x10);
        view.KeyUp(q);
        Assert.AreEqual("\x1b[97;2u\x1b[97;6:3u\x1b[113;7u\x1b[113;7:3u", sink.Bytes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CtrlAltDeadKeyCommandsDoNotStartComposition(bool extraCtrl)
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>8u"u8);
        layout.State = extraCtrl ? KeyboardState.LeftCtrl | KeyboardState.RightCtrl | KeyboardState.RightAlt
            : KeyboardState.LeftCtrl | KeyboardState.LeftAlt;
        KeyStroke quote = new(FakeKeyboardLayout.OemQuote, 0x28);
        Assert.IsTrue(view.KeyDown(quote));
        view.KeyUp(quote);
        TypeAltGrQ(view);
        Assert.AreEqual("\x1b[39;7u\x1b[113;7u", sink.Bytes);
    }

    private void TypeAltGrQ(SurfaceController view)
    {
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        layout.Set(VirtualKey.Q, "q", "q", "@", altGrNoShift: "@");
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Q, 0x10)));
        view.CharacterReceived('@', 0x10);
    }

    [TestMethod]
    [DataRow(FakeKeyboardLayout.OemQuote, 0x28)]
    [DataRow(VirtualKey.Enter, 0x1c)]
    [DataRow(VirtualKey.Back, 0x0e)]
    [DataRow(VirtualKey.Tab, 0x0f)]
    [DataRow(VirtualKey.Escape, 1)]
    [DataRow(VirtualKey.A, 0x1e)]
    public void FlushingOrCancellingAnAccentDoesNotConsumeLaterAltGrText(VirtualKey key, int scan)
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>8u"u8);
        KeyStroke quote = new(FakeKeyboardLayout.OemQuote, 0x28);
        Assert.IsFalse(view.KeyDown(quote));
        if (key == FakeKeyboardLayout.OemQuote)
        {
            Assert.IsFalse(view.KeyDown(quote with { WasDown = true }));
            view.CharacterReceived('\'', 0x28);
            view.KeyUp(quote);
        }
        else
        {
            view.KeyUp(quote);
            if (key == VirtualKey.A) layout.State = KeyboardState.LeftCtrl;
            KeyStroke command = new(key, (byte)scan);
            Assert.IsTrue(view.KeyDown(command));
            view.KeyUp(command);
        }
        sink.Input.Clear();
        TypeAltGrQ(view);
        Assert.AreEqual("\x1b[113;7u", sink.Bytes);
    }

    [TestMethod]
    public void OnlyACharacterCommitConsumesThePendingAccent()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>10u"u8);
        KeyStroke quote = new(FakeKeyboardLayout.OemQuote, 0x28);
        view.KeyDown(quote);
        view.KeyUp(quote);
        KeyStroke a = new(VirtualKey.A, 0x1e);
        view.KeyDown(a);
        view.KeyUp(a);
        view.KeyDown(new(VirtualKey.E, 0x12));
        view.CharacterReceived('é', 0x12);
        Assert.AreEqual("é", sink.Bytes);
    }

    [TestMethod]
    public void KittyCommandAlternatesExcludeControlsAndUnpairedSurrogates()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>31u"u8);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.LeftShift;
        layout.Set(VirtualKey.Number1, "1", "\u0001!\u007f", "");
        layout.Set(VirtualKey.A, "ф", "\ud800Ф\udc00", "\u0001");
        layout.Set(VirtualKey.B, "b", "\u0001🙂\u0085", "\u0002");
        view.KeyDown(new(VirtualKey.Number1, 2));
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.KeyDown(new(VirtualKey.B, 0x30));
        Assert.AreEqual("\x1b[49:33;6u\x1b[1092:1060:97;6u\x1b[98:128578;6u", sink.Bytes);
    }

    [TestMethod]
    public void MultiCharacterProbesFindPrintableScalarsAfterControls()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>31u"u8);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.LeftShift;
        layout.Set(VirtualKey.A, "\u0001😀", "Ф", "\u0001");
        view.KeyDown(new(VirtualKey.A, 0x1e));
        Assert.AreEqual("\x1b[128512:1060:97;6u", sink.Bytes);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        layout.Set(VirtualKey.Q, "q", "q", "\u0001@", altGrNoShift: "\u0001@");
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Q, 0x10)));
    }

    [TestMethod]
    [DataRow(false, false)] // No observed Alt key lifecycle.
    [DataRow(true, false)]  // Alt is still down.
    [DataRow(true, true)]   // No companion arrived before the next dispatch.
    public void EncodedAltNumberDoesNotSwallowStandaloneText(bool trackAlt, bool releaseAlt)
    {
        var ui = new Queue<Action>();
        using var view = new SurfaceController(ui.Enqueue, keyboardLayout: layout) { HasFocus = true, IsWindowActive = true };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        sink.Binding.Write("\x1b[>3u"u8);
        layout.State = KeyboardState.LeftAlt;
        KeyStroke alt = new(VirtualKey.Menu, 0x38);
        if (trackAlt) view.KeyDown(alt);
        KeyStroke zero = new(VirtualKey.NumberPad0, 0x52);
        view.KeyDown(zero);
        view.KeyUp(zero);
        if (!trackAlt || releaseAlt) layout.State = 0;
        if (releaseAlt)
        {
            view.KeyUp(alt);
            while (ui.TryDequeue(out var dispatch)) dispatch();
        }
        sink.Input.Clear();
        view.CharacterReceived('界', 0);
        Assert.AreEqual("界", sink.Bytes);
    }

    [TestMethod]
    public void EnhancedAltNumpadDoesNotSwallowTheNextPacket()
    {
        using var view = Open(out var sink);
        sink.Binding.Write("\x1b[>3u"u8);
        layout.State = KeyboardState.LeftAlt;
        KeyStroke one = new(VirtualKey.NumberPad1, 0x4f);
        view.KeyDown(one);
        view.KeyUp(one);
        sink.Input.Clear();
        layout.State = 0;
        Assert.IsFalse(view.KeyDown(new((VirtualKey)0xe7, 0)));
        view.CharacterReceived('界', 0);
        Assert.AreEqual("界", sink.Bytes);
    }

    [TestMethod]
    public void OnlyPhysicalCompanionsAreSuppressedAndRepeatsAreCountedOnce()
    {
        using var view = Open(out var sink);
        Assert.IsFalse(view.KeyDown(new(VirtualKey.A, 0x1e, RepeatCount: 2)));
        Assert.IsEmpty(sink.Input);
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Enter, 0x1c)));
        Assert.IsTrue(view.CharacterReceived('a', 0x1e, repeatCount: 2));
        view.CharacterReceived('\r', 0x1c);
        layout.State = KeyboardState.LeftShift;
        view.KeyDown(new(VirtualKey.Number1, 2));
        view.CharacterReceived('!', 2);
        view.KeyDown(new(VirtualKey.Tab, 15));
        view.CharacterReceived('\t', 15);
        layout.State = KeyboardState.LeftCtrl;
        view.KeyDown(new(VirtualKey.C, 0x2e));
        view.CharacterReceived('\x03', 0x2e);
        layout.State = KeyboardState.LeftAlt;
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('a', 0x1e);
        layout.State = 0;
        sink.Binding.Write("\x1b[?1h"u8);
        view.KeyDown(new(VirtualKey.Up, 0x48, true, 2));
        view.KeyDown(new(VirtualKey.F24, 0x76));
        Assert.AreEqual("\raa!\x1b[Z\x03\u001ba\x1bOA\x1bOA\x1b[45~", sink.Bytes);
        Assert.IsTrue(sink.Input.All(x => x.Kind == TerminalUserInputKind.Keyboard));
    }

    [TestMethod]
    public void Win32ReceivesOnlyAcceptedPressReleasePairsAndSystemKeysPassThrough()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        Assert.IsFalse(view.KeyUp(new(VirtualKey.K, 0x25)));
        Assert.IsFalse(view.KeyDown(new((VirtualKey)0xe5, 0)));
        layout.State = KeyboardState.LeftAlt;
        Assert.IsFalse(view.KeyDown(new(VirtualKey.F4, 0x3e)));
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Space, 0x39)));
        layout.State = KeyboardState.LeftSuper;
        Assert.IsFalse(view.KeyDown(new(VirtualKey.A, 0x1e)));
        layout.State = 0;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Up, 0)));
        Assert.IsTrue(view.KeyUp(new(VirtualKey.Up, 0x48, true)));
        Assert.IsFalse(view.KeyUp(new(VirtualKey.Up, 0)));
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('a', 0x1e);
        view.KeyUp(new(VirtualKey.A, 0x1e));
        Assert.AreEqual("\x1b[38;72;0;1;256;1_\x1b[38;72;0;0;256;1_\x1b[65;30;97;1;0;1_\x1b[65;30;97;0;0;1_",
            sink.Bytes);
    }

    [TestMethod]
    public void LayoutCommitsDeadKeyPairsAndAltGrTextButNotCtrlAltCommands()
    {
        using var view = Open(out var sink);
        KeyStroke dead = new(FakeKeyboardLayout.OemQuote, 0x28);
        Assert.IsFalse(view.KeyDown(dead));
        view.KeyUp(dead);
        Assert.IsFalse(view.KeyDown(new(VirtualKey.E, 0x12)));
        view.CharacterReceived('é', 0x12);
        view.KeyUp(new(VirtualKey.E, 0x12));
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        view.KeyDown(dead);
        view.KeyUp(dead);
        layout.State = 0;
        view.KeyDown(new(VirtualKey.X, 0x2d));
        view.CharacterReceived('\'', 0x2d);
        view.CharacterReceived('x', 0x2d);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.RightAlt;
        layout.Set(VirtualKey.Q, "q", "q", "@", altGrNoShift: "@");
        layout.Set(VirtualKey.E, "e", "e", "€", altGrNoShift: "€");
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Q, 0x10)));
        view.KeyDown(new(VirtualKey.E, 0x12));
        Assert.AreEqual("é'x", sink.Bytes);
        view.CharacterReceived('@', 0x10);
        view.CharacterReceived('€', 0x12);
        layout.State = KeyboardState.LeftCtrl | KeyboardState.LeftAlt;
        view.KeyDown(new(VirtualKey.E, 0x12));
        view.CharacterReceived('€', 0x12);
        Assert.AreEqual("é'x@€\x1b\x05", sink.Bytes);
    }

    [TestMethod]
    public void StandaloneUnicodeCannotConsumeOrInheritPhysicalKeys()
    {
        using var view = Open(out var sink);
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.KeyDown(new(VirtualKey.Tab, 15));
        view.CharacterReceived('界', 0);
        view.CharacterReceived('\ud83d', 0);
        view.CharacterReceived('\ude00', 0);
        view.CharacterReceived('\ud83d', 0);
        view.CharacterReceived('a', 0x1e);
        view.CharacterReceived('\ude00', 0);
        view.CharacterReceived('\t', 15);
        view.KeyDown(new(VirtualKey.B, 0x30));
        view.CharacterReceived('\ud83d', 0x30);
        view.CharacterReceived('\ude42', 0x30);
        CollectionAssert.AreEqual(new[] { "\t", "界", "😀", "a", "🙂" }, sink.Input.Select(x => x.Bytes).ToArray());
    }

    [TestMethod]
    public void KeypadDistinguishesNavigationApplicationAndAltComposition()
    {
        using var view = Open(out var sink);
        KeyStroke eight = new(VirtualKey.NumberPad8, 0x48);
        view.KeyDown(new(VirtualKey.Up, 0x48));
        layout.State = KeyboardState.NumLock;
        view.KeyDown(eight);
        view.KeyDown(new(VirtualKey.Up, 0x48, true));
        view.CharacterReceived('8', 0x48);
        sink.Binding.Write("\x1b="u8);
        Assert.IsFalse(view.KeyDown(eight));
        Assert.AreEqual("\x1b[A\x1b[A8", sink.Bytes);
        view.CharacterReceived('8', 0x48);
        view.KeyUp(eight);
        KeyStroke alt = new(VirtualKey.Menu, 0x38);
        layout.State |= KeyboardState.LeftAlt;
        view.KeyDown(alt);
        view.KeyDown(eight);
        view.KeyUp(eight);
        view.KeyDown(new(VirtualKey.NumberPad0, 0x52));
        layout.State = KeyboardState.NumLock;
        view.KeyUp(alt);
        view.CharacterReceived('P', 0x38);
        Assert.AreEqual("\x1b[A\x1b[A88P", sink.Bytes);
    }

    [TestMethod]
    public void HostCanClaimOnePastePerPressOrLeaveCtrlVToTheProgram()
    {
        using var view = Open(out var sink);
        KeyStroke v = new(VirtualKey.V, 0x2f);
        layout.State = KeyboardState.LeftCtrl;
        view.KeyDown(v);
        view.CharacterReceived('\x16', 0x2f);
        view.KeyUp(v);
        var requests = new List<TerminalPasteRequestedEventArgs>();
        view.PasteRequested += (_, args) =>
        {
            requests.Add(args);
            args.Handled = args.IsShiftPressed;
        };
        view.KeyDown(v);
        view.CharacterReceived('\x16', 0x2f);
        view.KeyUp(v);
        layout.State |= KeyboardState.LeftShift;
        Assert.IsTrue(view.KeyDown(v));
        Assert.IsTrue(view.KeyDown(v with { WasDown = true, RepeatCount = 3 }));
        Assert.IsTrue(view.CharacterReceived('\x16', 0x2f));
        Assert.IsTrue(view.KeyUp(v));
        Assert.HasCount(2, requests);
        Assert.IsFalse(requests[0].IsShiftPressed);
        var ticket = requests[1];
        Assert.IsTrue(ticket.IsShiftPressed);
        Assert.ThrowsExactly<ArgumentNullException>(() => ticket.TryPaste(null!));
        sink.Binding.Write("\x1b[?2004h"u8);
        Assert.AreEqual(TerminalPasteStatus.Sent, ticket.TryPaste("ok").Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, ticket.TryPaste("again").Status);
        CollectionAssert.AreEqual(new[]
        {
            (TerminalUserInputKind.Keyboard, "\x16"), (TerminalUserInputKind.Keyboard, "\x16"),
            (TerminalUserInputKind.Paste, "\x1b[200~ok\x1b[201~")
        }, sink.Input);
    }

    [TestMethod]
    [DataRow(TerminalUserInputKind.Keyboard)]
    [DataRow(TerminalUserInputKind.Paste)]
    public void InputBetweenNativeFaultAndWorkerNotificationRetiresWithoutThrowing(TerminalUserInputKind kind)
    {
        var writer = new NativeWriterFault();
        var ui = new Queue<Action>();
        using var view = new SurfaceController(ui.Enqueue, measureViewport: writer.Measure, keyboardLayout: layout)
        {
            HasFocus = true, IsWindowActive = true
        };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, binding) => new Sink(binding));
        view.SetViewport(new(320, 200, 1, 1));
        int faults = 0;
        view.Faulted += (_, _) => faults++;

        writer.OverflowReplies();

        if (kind == TerminalUserInputKind.Keyboard) view.KeyDown(new(VirtualKey.Enter, 0x1c));
        else Assert.AreEqual(TerminalPasteStatus.Ineligible, view.TryPaste("text").Status);
        while (ui.TryDequeue(out var dispatch)) dispatch();
        Assert.AreEqual(1, faults);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InlinePasteFaultAllowsWorkerStateReadBeforeHandlerReturns(bool confirm)
    {
        var writer = new NativeWriterFault();
        using var view = new SurfaceController(action => action(), measureViewport: writer.Measure);
        var sink = view.Connect(TerminalStreamKind.Empty, (_, binding) => new Sink(binding));
        view.SetViewport(new(320, 200, 1, 1));
        var decision = confirm ? view.TryPaste("text\n").Confirmation : null;
        int faults = 0;
        bool readCompleted = false;
        view.Faulted += (_, _) =>
        {
            faults++;
            readCompleted = Task.Run(() => view.State).Wait(TimeSpan.FromSeconds(2));
        };
        writer.OverflowReplies();

        var result = confirm ? decision!.TryConfirm() : view.TryPaste("text");
        Assert.AreEqual(TerminalPasteStatus.Ineligible, result.Status);
        Assert.AreEqual(1, faults);
        Assert.IsTrue(readCompleted);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(Interruption.Focus)]
    [DataRow(Interruption.Window)]
    [DataRow(Interruption.Hide)]
    [DataRow(Interruption.Cover)]
    [DataRow(Interruption.Reset)]
    [DataRow(Interruption.End)]
    [DataRow(Interruption.Detach)]
    [DataRow(Interruption.Fault)]
    [DataRow(Interruption.Dispose)]
    public void InterruptedInputNeverRevivesOldTicketsKeysOrSurrogates(Interruption interruption)
    {
        using var view = Open(out var sink);
        var ticket = Request(view);
        var decision = view.TryPaste("a\n").Confirmation;
        Assert.IsNotNull(decision);
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('\ud83d', 0);
        Interrupt(view, sink, interruption);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, ticket.TryPaste("stale").Status);
        view.CharacterReceived('\ude00', 0);
        view.CharacterReceived('a', 0x1e);
        Assert.IsFalse(view.KeyUp(new(VirtualKey.A, 0x1e)));
        Assert.IsEmpty(sink.Input);
        if (interruption == Interruption.Focus)
        {
            Assert.AreEqual(TerminalPasteStatus.Sent, decision.TryConfirm().Status);
            Assert.AreEqual((TerminalUserInputKind.Paste, "a\r"), sink.Input.Single());
        }
        else
        {
            Assert.AreEqual(TerminalPasteStatus.Ineligible, decision.TryConfirm().Status);
            Assert.IsEmpty(sink.Input);
        }
    }

    private static void Interrupt(SurfaceController view, Sink sink, Interruption reason)
    {
        switch (reason)
        {
            case Interruption.Focus: view.HasFocus = false; view.HasFocus = true; break;
            case Interruption.Window: view.IsWindowActive = false; view.IsWindowActive = true; break;
            case Interruption.Hide: view.IsHidden = true; view.IsHidden = false; break;
            case Interruption.Cover: view.IsInputEnabled = false; view.IsInputEnabled = true; break;
            case Interruption.Unload: view.SetViewport(null); view.SetViewport(Size); break;
            case Interruption.Reset: Task.Run(sink.Binding.Reset).GetAwaiter().GetResult(); break;
            case Interruption.End: sink.Binding.Complete(); break;
            case Interruption.Detach: sink.Binding.Dispose(); break;
            case Interruption.Fault:
                var flood = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
                Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.Write(flood));
                break;
            case Interruption.Dispose: view.Dispose(); break;
        }
    }

    public enum Interruption { Focus, Window, Hide, Cover, Unload, Reset, End, Detach, Fault, Dispose }

    private TerminalPasteRequestedEventArgs Request(SurfaceController view)
    {
        TerminalPasteRequestedEventArgs? request = null;
        view.PasteRequested += (_, args) => { request = args; args.Handled = true; };
        layout.State = KeyboardState.LeftCtrl;
        view.KeyDown(new(VirtualKey.V, 0x2f));
        layout.State = 0;
        Assert.IsNotNull(request);
        return request;
    }

    [TestMethod]
    public void ScrollingMovesOnlyWhenInputProducesBytes()
    {
        using var view = Open(out var sink);
        sink.Binding.Write(Encoding.UTF8.GetBytes(new string('\n', 80)));
        view.ScrollToTop();
        Assert.IsTrue(view.State.Scrollbar.Maximum > 0);
        sink.Binding.Write("\x1b[?2004h\x1b[6n"u8);
        Assert.AreEqual(TerminalPasteStatus.Empty, view.TryPaste("").Status);
        KeyStroke shift = new(VirtualKey.Shift, 0x2a);
        view.KeyDown(shift);
        view.KeyUp(shift);
        view.KeyDown(new(FakeKeyboardLayout.OemQuote, 0x28));
        view.KeyDown(new(VirtualKey.E, 0x12));
        Assert.IsEmpty(sink.Input);
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
        view.CharacterReceived('é', 0x12);
        Assert.IsTrue(view.State.Scrollbar.IsPinnedToBottom);
        view.ScrollToTop();
        view.KeyUp(new(VirtualKey.E, 0x12));
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
        Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("paste").Status);
        Assert.IsTrue(view.State.Scrollbar.IsPinnedToBottom);
    }

    [TestMethod]
    public void DelayedPasteDoesNotKeepTheDestinationAlive()
    {
        var (weak, ticket, decision) = Abandon();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.IsFalse(weak.IsAlive);
        Task.Factory.StartNew(() =>
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => decision.TryConfirm());
            Assert.ThrowsExactly<InvalidOperationException>(decision.Dismiss);
        }, TaskCreationOptions.LongRunning).GetAwaiter().GetResult();
        Assert.AreEqual(TerminalPasteStatus.Ineligible, ticket.TryPaste("late").Status);
        Assert.AreEqual(TerminalPasteStatus.Ineligible, decision.TryConfirm().Status);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private (WeakReference, TerminalPasteRequestedEventArgs, TerminalPasteConfirmation) Abandon()
    {
        using var view = Open(out _);
        return (new(view), Request(view), view.TryPaste("a\n").Confirmation!);
    }

    [TestMethod]
    public void BothPastePathsRequireTheUiThread()
    {
        using var view = Open(out var sink);
        var ticket = Request(view);
        Task.Factory.StartNew(() =>
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => ticket.TryPaste("late"));
            Assert.ThrowsExactly<InvalidOperationException>(() => view.TryPaste("late"));
        }, TaskCreationOptions.LongRunning).GetAwaiter().GetResult();
        Assert.AreEqual(TerminalPasteStatus.Sent, ticket.TryPaste("v").Status);
        Assert.AreEqual((TerminalUserInputKind.Paste, "v"), sink.Input.Single());
    }

    [TestMethod]
    public void NavigationAndPasteAreNeverTrappedWhenTypingIsDisabled()
    {
        var display = new HeadlessPresentation();
        using var view = new SurfaceController(_ => { }, display, keyboardLayout: layout)
        {
            HasFocus = true, IsWindowActive = true
        };
        view.PasteRequested += (_, _) => Assert.Fail("Ineligible paste request");
        void PassThrough()
        {
            layout.State = 0;
            Assert.IsFalse(view.KeyDown(new(VirtualKey.Tab, 15)));
            Assert.IsFalse(view.CharacterReceived('a', 0));
            layout.State = KeyboardState.LeftCtrl;
            Assert.IsFalse(view.KeyDown(new(VirtualKey.V, 0x2f)));
        }
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        PassThrough();
        view.SetViewport(new(320, 200, 1, 1));
        view.HasFocus = false;
        PassThrough();
        view.IsWindowActive = false;
        view.HasFocus = true;
        PassThrough();
        view.IsHidden = true;
        view.IsWindowActive = true;
        PassThrough();
        view.IsInputEnabled = false;
        view.IsHidden = false;
        PassThrough();
        view.IsInputEnabled = true;
        sink.Binding.Complete();
        PassThrough();
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    public void HelpUsesWindowsAndExtendedSetOneCodesAndVirtualFallback()
    {
        using var view = Open(out var sink);
        view.KeyDown(new(VirtualKey.Help, 0x63));
        view.KeyDown(new(VirtualKey.Help, 0x3b, true));
        view.KeyDown(new(VirtualKey.Help, 0));
        view.KeyDown(new((VirtualKey)0xff, 0x7f));
        view.CharacterReceived('(', 0x7f);
        Assert.AreEqual("\x1b[28~\x1b[28~\x1b[28~(", sink.Bytes);
    }

    [TestMethod]
    public void NonExtendedNavigationOverridesNumLockOnShiftedKeypad()
    {
        using var view = Open(out var sink);
        layout.State = KeyboardState.NumLock | KeyboardState.LeftShift;
        view.KeyDown(new(VirtualKey.Up, 0x48));
        view.KeyDown(new(VirtualKey.Home, 0x47));
        Assert.AreEqual("\x1b[1;2A\x1b[1;2H", sink.Bytes);
    }

    [TestMethod]
    public void StandaloneCommitsPreserveControlTextAndSupplementaryAltNumbers()
    {
        using var view = Open(out var sink);
        layout.State = KeyboardState.LeftAlt;
        KeyStroke alt = new(VirtualKey.Menu, 0x38);
        view.KeyDown(alt);
        view.KeyDown(new(VirtualKey.NumberPad1, 0x4f));
        layout.State = 0;
        view.KeyUp(alt);
        view.CharacterReceived('\ud83d', 0x38);
        view.CharacterReceived('\ude00', 0x38);
        view.KeyDown(new(VirtualKey.Tab, 15));
        view.CharacterReceived('\t', 15);
        view.CharacterReceived('\t', 0);
        view.CharacterReceived('\x7f', 0);
        Assert.AreEqual("😀\t\t\x7f", sink.Bytes);
    }

    [TestMethod]
    public void Win32ReportsModifiersAndReleasesWithoutLeavingHistory()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write(Encoding.UTF8.GetBytes("\x1b[?9001h" + new string('\n', 80)));
        KeyStroke key = new(VirtualKey.Left, 0x4b, true);
        view.KeyDown(key);
        view.ScrollToTop();
        view.KeyUp(key);
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
        layout.State = KeyboardState.LeftCtrl;
        view.KeyDown(new(VirtualKey.Control, 0x1d));
        Assert.HasCount(3, sink.Input);
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
    }

    [TestMethod]
    public void UnrelatedCharacterMessagesDoNotInterruptAStandaloneSurrogatePair()
    {
        using var view = Open(out var sink);
        view.KeyDown(new(VirtualKey.Tab, 15));
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('\ud83d', 0);
        Assert.IsFalse(view.CharacterReceived('x', 0x2d));
        Assert.IsTrue(view.CharacterReceived('\t', 15));
        Assert.IsTrue(view.CharacterReceived('\x7f', 0x1e));
        view.CharacterReceived('\ude00', 0);
        Assert.AreEqual("\t😀", sink.Bytes);
    }

    [TestMethod]
    public void Win32ExpandsAPhysicalSupplementaryCommitIntoTwoUtf16Records()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        view.KeyDown(new(VirtualKey.B, 0x30));
        view.CharacterReceived('\ud83d', 0x30);
        Assert.IsEmpty(sink.Input);
        view.CharacterReceived('\ude00', 0x30);
        view.KeyUp(new(VirtualKey.B, 0x30));
        Assert.AreEqual("\x1b[66;48;55357;1;0;1_\x1b[66;48;56832;1;0;1_\x1b[66;48;0;0;0;1_", sink.Bytes);
    }

    [TestMethod]
    public void KeypadDecimalKeepsLayoutTextInVtAndPhysicalIdentityInWin32AndKitty()
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        layout.State = KeyboardState.NumLock;
        void Decimal(char separator)
        {
            view.KeyDown(new(VirtualKey.Decimal, 0x53));
            view.CharacterReceived(separator, 0x53);
        }
        Decimal('.');
        Decimal(',');
        Decimal('٫');
        sink.Binding.Write("\x1b[?9001h"u8);
        Decimal(',');
        sink.Binding.Write("\x1b[>8u"u8);
        Decimal(',');
        CollectionAssert.AreEqual(new[] { ".", ",", "٫", "\x1b[110;83;44;1;32;1_", "\x1b[57409;129u" },
            sink.Input.Select(x => x.Bytes).ToArray());
    }

    [TestMethod]
    public void NumLockOffRemapsNavigationButNotIndependentKeypadText()
    {
        using var view = Open(out var sink);
        view.KeyDown(new((VirtualKey)0x92, 0x59)); // VK_OEM_NEC_EQUAL
        view.CharacterReceived('=', 0x59);
        view.KeyDown(new((VirtualKey)0xc2, 0x7e)); // Brazilian keypad comma
        view.CharacterReceived(',', 0x7e);
        view.KeyDown(new(VirtualKey.Separator, 0x7f));
        view.CharacterReceived(';', 0x7f);
        view.KeyDown(new(VirtualKey.Up, 0x48));
        view.KeyDown(new(VirtualKey.Delete, 0x53));
        Assert.AreEqual("=,;\x1b[A\x1b[3~", sink.Bytes);
    }

    [TestMethod]
    [DataRow(VirtualKey.Clear, 12)]
    [DataRow((VirtualKey)0xfe, 254)] // VK_OEM_CLEAR
    public void Win32ReportsSyntheticKeypadClearWithoutACharacterMessage(VirtualKey key, int vk)
    {
        using var view = Open(out var sink, TerminalInputMode.Win32WhenRequested);
        sink.Binding.Write("\x1b[?9001h"u8);
        KeyStroke clear = new(key, 0);
        Assert.IsTrue(view.KeyDown(clear));
        Assert.HasCount(1, sink.Input);
        Assert.AreEqual($"\x1b[{vk};0;0;1;0;1_", sink.Input[0].Bytes);
        Assert.IsTrue(view.KeyUp(clear));
        Assert.HasCount(2, sink.Input);
        Assert.AreEqual($"\x1b[{vk};0;0;0;0;1_", sink.Input[1].Bytes);
    }

    private sealed class ModeSink(ITerminalViewBinding binding, Func<TerminalInputMode> mode) : Sink(binding), ITerminalByteSink
    {
        public TerminalInputMode InputMode => mode();
    }

    private class Sink(ITerminalViewBinding binding) : ITerminalByteSink
    {
        public ITerminalViewBinding Binding => binding;
        public List<(TerminalUserInputKind Kind, string Bytes)> Input { get; } = [];
        public string Bytes => string.Concat(Input.Select(x => x.Bytes));
        public string Replies = "";
        public void OnFocusChanged(bool focused, ReadOnlySpan<byte> report) => Assert.IsTrue(report.IsEmpty);
        internal Action? OnInput { get; set; }
        public void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind)
        {
            Input.Add((kind, Encoding.UTF8.GetString(bytes)));
            OnInput?.Invoke();
        }
        public void SendProtocolReply(ReadOnlySpan<byte> bytes) => Replies += Encoding.UTF8.GetString(bytes);
    }
}
