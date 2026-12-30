using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.System;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class TerminalInputTests
{
    [TestMethod]
    public void ToolbarPasteRequiresALiveVisibleDestinationButNotKeyboardFocus()
    {
        var display = new HeadlessPresentation();
        using var view = new SurfaceController(_ => { }, display);
        var sink = view.Connect(TerminalStreamKind.VtRepaint, (_, binding) => new Sink(binding));
        Assert.IsFalse(view.TryPaste("unmeasured"));
        view.SetViewport(new(320, 200, 1, 1));
        view.InputMode = TerminalInputMode.Vt;
        Assert.IsFalse(view.TryPaste("priming"));
        sink.Binding.CommitInitialVt();
        sink.Binding.Write("\x1b[?2004h\x1b[6n"u8);
        Assert.IsFalse(view.TryPaste(""));
        Assert.IsTrue(view.TryPaste("字"));
        view.IsHidden = true;
        Assert.IsFalse(view.TryPaste("hidden"));
        view.IsHidden = false;
        view.IsInputEnabled = false;
        Assert.IsFalse(view.TryPaste("covered"));
        view.IsInputEnabled = true;
        view.SetViewport(null);
        Assert.IsFalse(view.TryPaste("unloaded"));
        view.SetViewport(new(320, 200, 1, 1));
        view.InputMode = TerminalInputMode.Disabled;
        Assert.IsFalse(view.TryPaste("disabled"));
        view.InputMode = TerminalInputMode.Vt;
        sink.Binding.Complete();
        Assert.IsFalse(view.TryPaste("ended"));
        Assert.AreEqual((TerminalUserInputKind.Paste, "\x1b[200~字\x1b[201~"), sink.Input.Single());
        Assert.AreEqual("\x1b[1;1R", sink.Replies);
        Assert.ThrowsExactly<ArgumentNullException>(() => view.TryPaste(null!));
        view.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => view.TryPaste("late"));
    }

    private readonly FakeKeyboardLayout layout = new();
    private SurfaceController Open(out Sink sink)
    {
        var view = new SurfaceController(_ => { }, keyboardLayout: layout)
        {
            InputMode = TerminalInputMode.Vt, HasFocus = true, IsWindowActive = true
        };
        sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        return view;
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
        layout.Modifiers = KeyModifiers.Shift;
        view.KeyDown(new(VirtualKey.Number1, 2));
        view.CharacterReceived('!', 2);
        view.KeyDown(new(VirtualKey.Tab, 15));
        view.CharacterReceived('\t', 15);
        layout.Modifiers = KeyModifiers.Ctrl;
        view.KeyDown(new(VirtualKey.C, 0x2e));
        view.CharacterReceived('\x03', 0x2e);
        layout.Modifiers = KeyModifiers.Alt;
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('a', 0x1e);
        layout.Modifiers = 0;
        sink.Binding.Write("\x1b[?1h"u8);
        view.KeyDown(new(VirtualKey.Up, 0x48, true, 2));
        view.KeyDown(new(VirtualKey.F24, 0x76));
        Assert.AreEqual("\raa!\x1b[Z\x03\u001ba\x1bOA\x1bOA\x1b[45~", string.Concat(sink.Input.Select(x => x.Bytes)));
        Assert.IsTrue(sink.Input.All(x => x.Kind == TerminalUserInputKind.Keyboard));
    }

    [TestMethod]
    public void Win32ReceivesOnlyAcceptedPressReleasePairsAndSystemKeysPassThrough()
    {
        using var view = Open(out var sink);
        view.InputMode = TerminalInputMode.Win32WhenRequested;
        sink.Binding.Write("\x1b[?9001h"u8);
        Assert.IsFalse(view.KeyUp(new(VirtualKey.K, 0x25)));
        Assert.IsFalse(view.KeyDown(new((VirtualKey)0xe5, 0)));
        layout.Modifiers = KeyModifiers.Alt;
        Assert.IsFalse(view.KeyDown(new(VirtualKey.F4, 0x3e)));
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Space, 0x39)));
        layout.Modifiers = KeyModifiers.Super;
        Assert.IsFalse(view.KeyDown(new(VirtualKey.A, 0x1e)));
        layout.Modifiers = 0;
        Assert.IsTrue(view.KeyDown(new(VirtualKey.Up, 0)));
        Assert.IsTrue(view.KeyUp(new(VirtualKey.Up, 0x48, true)));
        Assert.IsFalse(view.KeyUp(new(VirtualKey.Up, 0)));
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('a', 0x1e);
        view.KeyUp(new(VirtualKey.A, 0x1e));
        Assert.AreEqual("\x1b[38;72;0;1;256;1_\x1b[38;72;0;0;256;1_\x1b[65;30;97;1;0;1_\x1b[65;30;97;0;0;1_",
            string.Concat(sink.Input.Select(x => x.Bytes)));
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
        layout.Modifiers = KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.RightAlt;
        view.KeyDown(dead);
        view.KeyUp(dead);
        layout.Modifiers = 0;
        view.KeyDown(new(VirtualKey.X, 0x2d));
        view.CharacterReceived('\'', 0x2d);
        view.CharacterReceived('x', 0x2d);
        layout.Modifiers = KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.RightAlt;
        Assert.IsFalse(view.KeyDown(new(VirtualKey.Q, 0x10)));
        view.KeyDown(new(VirtualKey.E, 0x12));
        Assert.AreEqual("é'x", string.Concat(sink.Input.Select(x => x.Bytes)));
        view.CharacterReceived('@', 0x10);
        view.CharacterReceived('€', 0x12);
        layout.Modifiers = KeyModifiers.Ctrl | KeyModifiers.Alt;
        view.KeyDown(new(VirtualKey.E, 0x12));
        view.CharacterReceived('€', 0x12);
        Assert.AreEqual("é'x@€\x1b\x05", string.Concat(sink.Input.Select(x => x.Bytes)));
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
        layout.Modifiers = KeyModifiers.NumLock;
        view.KeyDown(eight);
        view.KeyDown(new(VirtualKey.Up, 0x48, true));
        view.CharacterReceived('8', 0x48);
        sink.Binding.Write("\x1b="u8);
        view.KeyDown(eight);
        Assert.AreEqual("\x1b[A\x1b[A88", string.Concat(sink.Input.Select(x => x.Bytes)));
        view.CharacterReceived('8', 0x48);
        view.KeyUp(eight);
        KeyStroke alt = new(VirtualKey.Menu, 0x38);
        layout.Modifiers |= KeyModifiers.Alt;
        view.KeyDown(alt);
        view.KeyDown(eight);
        view.KeyUp(eight);
        view.KeyDown(new(VirtualKey.NumberPad0, 0x52));
        layout.Modifiers = KeyModifiers.NumLock;
        view.KeyUp(alt);
        view.CharacterReceived('P', 0x38);
        Assert.AreEqual("\x1b[A\x1b[A88P", string.Concat(sink.Input.Select(x => x.Bytes)));
    }

    [TestMethod]
    public void HostCanClaimOnePastePerPressOrLeaveCtrlVToTheProgram()
    {
        using var view = Open(out var sink);
        KeyStroke v = new(VirtualKey.V, 0x2f);
        layout.Modifiers = KeyModifiers.Ctrl;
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
        layout.Modifiers |= KeyModifiers.Shift;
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
        Assert.IsTrue(ticket.TryPaste("ok"));
        Assert.IsFalse(ticket.TryPaste("again"));
        CollectionAssert.AreEqual(new[]
        {
            (TerminalUserInputKind.Keyboard, "\x16"), (TerminalUserInputKind.Keyboard, "\x16"),
            (TerminalUserInputKind.Paste, "\x1b[200~ok\x1b[201~")
        }, sink.Input);
    }

    [TestMethod]
    [DataRow(TerminalUserInputKind.Keyboard)]
    [DataRow(TerminalUserInputKind.Paste)]
    public unsafe void InputBetweenNativeFaultAndWorkerNotificationRetiresWithoutThrowing(TerminalUserInputKind kind)
    {
        SurfaceHandle? surface = null;
        NativeMethods.Status Measure(SurfaceHandle handle, in Viewport viewport, out NativeMethods.LayoutResult result)
        {
            surface = handle;
            return NativeMethods.SetViewport(handle, in viewport, out result);
        }
        var ui = new Queue<Action>();
        using var view = new SurfaceController(ui.Enqueue, measureViewport: Measure, keyboardLayout: layout)
        {
            InputMode = TerminalInputMode.Vt, HasFocus = true, IsWindowActive = true
        };
        var sink = view.Connect(TerminalStreamKind.Empty, (_, binding) => new Sink(binding));
        view.SetViewport(new(320, 200, 1, 1));
        Assert.IsNotNull(surface);
        int faults = 0;
        view.Faulted += (_, _) => faults++;

        // Stop at the exact point after the native writer has overflowed the
        // reply queue but before SurfaceHandle.Check publishes the fault.
        var flood = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
        SurfaceHandle.WriteResult result;
        fixed (byte* data = flood)
            Assert.AreEqual(NativeMethods.Status.Faulted,
                NativeMethods.Write(surface, data, (nuint)flood.Length, null, 0, &result, out _));

        if (kind == TerminalUserInputKind.Keyboard) view.KeyDown(new(VirtualKey.Enter, 0x1c));
        else Assert.IsFalse(view.TryPaste("text"));
        while (ui.TryDequeue(out var dispatch)) dispatch();
        Assert.AreEqual(1, faults);
        Assert.IsEmpty(sink.Input);
    }

    [TestMethod]
    [DataRow(Interruption.Focus)]
    [DataRow(Interruption.Window)]
    [DataRow(Interruption.Hide)]
    [DataRow(Interruption.Cover)]
    [DataRow(Interruption.Mode)]
    [DataRow(Interruption.Reset)]
    [DataRow(Interruption.End)]
    [DataRow(Interruption.Detach)]
    [DataRow(Interruption.Fault)]
    [DataRow(Interruption.Dispose)]
    public void InterruptedInputNeverRevivesOldTicketsKeysOrSurrogates(Interruption interruption)
    {
        using var view = Open(out var sink);
        var ticket = Request(view);
        view.KeyDown(new(VirtualKey.A, 0x1e));
        view.CharacterReceived('\ud83d', 0);
        switch (interruption)
        {
            case Interruption.Focus: view.HasFocus = false; view.HasFocus = true; break;
            case Interruption.Window: view.IsWindowActive = false; view.IsWindowActive = true; break;
            case Interruption.Hide: view.IsHidden = true; view.IsHidden = false; break;
            case Interruption.Cover: view.IsInputEnabled = false; view.IsInputEnabled = true; break;
            case Interruption.Mode: view.InputMode = TerminalInputMode.Win32WhenRequested; break;
            case Interruption.Reset: Task.Run(sink.Binding.Reset).GetAwaiter().GetResult(); break;
            case Interruption.End: sink.Binding.Complete(); break;
            case Interruption.Detach: sink.Binding.Dispose(); break;
            case Interruption.Fault:
                var flood = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("\x1b[6n", 12000)));
                Assert.ThrowsExactly<InvalidOperationException>(() => sink.Binding.Write(flood));
                break;
            case Interruption.Dispose: view.Dispose(); break;
        }
        Assert.IsFalse(ticket.TryPaste("stale"));
        view.CharacterReceived('\ude00', 0);
        view.CharacterReceived('a', 0x1e);
        Assert.IsFalse(view.KeyUp(new(VirtualKey.A, 0x1e)));
        Assert.IsEmpty(sink.Input);
    }

    public enum Interruption { Focus, Window, Hide, Cover, Mode, Reset, End, Detach, Fault, Dispose }

    private TerminalPasteRequestedEventArgs Request(SurfaceController view)
    {
        TerminalPasteRequestedEventArgs? request = null;
        view.PasteRequested += (_, args) => { request = args; args.Handled = true; };
        layout.Modifiers = KeyModifiers.Ctrl;
        view.KeyDown(new(VirtualKey.V, 0x2f));
        layout.Modifiers = 0;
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
        Assert.IsFalse(view.TryPaste(""));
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
        Assert.IsTrue(view.TryPaste("paste"));
        Assert.IsTrue(view.State.Scrollbar.IsPinnedToBottom);
    }

    [TestMethod]
    public void DelayedPasteDoesNotKeepTheDestinationAlive()
    {
        var (weak, ticket) = Abandon();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.IsFalse(weak.IsAlive);
        Assert.IsFalse(ticket.TryPaste("late"));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private (WeakReference, TerminalPasteRequestedEventArgs) Abandon()
    {
        using var view = Open(out _);
        return (new(view), Request(view));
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
        Assert.IsTrue(ticket.TryPaste("v"));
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
            layout.Modifiers = 0;
            Assert.IsFalse(view.KeyDown(new(VirtualKey.Tab, 15)));
            Assert.IsFalse(view.CharacterReceived('a', 0));
            layout.Modifiers = KeyModifiers.Ctrl;
            Assert.IsFalse(view.KeyDown(new(VirtualKey.V, 0x2f)));
        }
        var sink = view.Connect(TerminalStreamKind.Empty, (_, b) => new Sink(b));
        PassThrough();
        view.InputMode = TerminalInputMode.Vt;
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
        view.InputMode = TerminalInputMode.Disabled;
        PassThrough();
        view.InputMode = TerminalInputMode.Vt;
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
        Assert.AreEqual("\x1b[28~\x1b[28~\x1b[28~(", string.Concat(sink.Input.Select(x => x.Bytes)));
    }

    [TestMethod]
    public void NonExtendedNavigationOverridesNumLockOnShiftedKeypad()
    {
        using var view = Open(out var sink);
        layout.Modifiers = KeyModifiers.NumLock | KeyModifiers.Shift;
        view.KeyDown(new(VirtualKey.Up, 0x48));
        view.KeyDown(new(VirtualKey.Home, 0x47));
        Assert.AreEqual("\x1b[1;2A\x1b[1;2H", string.Concat(sink.Input.Select(x => x.Bytes)));
    }

    [TestMethod]
    public void StandaloneCommitsPreserveControlTextAndSupplementaryAltNumbers()
    {
        using var view = Open(out var sink);
        layout.Modifiers = KeyModifiers.Alt;
        KeyStroke alt = new(VirtualKey.Menu, 0x38);
        view.KeyDown(alt);
        view.KeyDown(new(VirtualKey.NumberPad1, 0x4f));
        layout.Modifiers = 0;
        view.KeyUp(alt);
        view.CharacterReceived('\ud83d', 0x38);
        view.CharacterReceived('\ude00', 0x38);
        view.KeyDown(new(VirtualKey.Tab, 15));
        view.CharacterReceived('\t', 15);
        view.CharacterReceived('\t', 0);
        view.CharacterReceived('\x7f', 0);
        Assert.AreEqual("😀\t\t\x7f", string.Concat(sink.Input.Select(x => x.Bytes)));
    }

    [TestMethod]
    public void Win32ReportsModifiersAndReleasesWithoutLeavingHistory()
    {
        using var view = Open(out var sink);
        view.InputMode = TerminalInputMode.Win32WhenRequested;
        sink.Binding.Write(Encoding.UTF8.GetBytes("\x1b[?9001h" + new string('\n', 80)));
        KeyStroke key = new(VirtualKey.Left, 0x4b, true);
        view.KeyDown(key);
        view.ScrollToTop();
        view.KeyUp(key);
        Assert.AreEqual(0UL, view.State.Scrollbar.Offset);
        layout.Modifiers = KeyModifiers.Ctrl;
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
        Assert.AreEqual("\t😀", string.Concat(sink.Input.Select(x => x.Bytes)));
    }

    [TestMethod]
    public void Win32ExpandsAPhysicalSupplementaryCommitIntoTwoUtf16Records()
    {
        using var view = Open(out var sink);
        view.InputMode = TerminalInputMode.Win32WhenRequested;
        sink.Binding.Write("\x1b[?9001h"u8);
        view.KeyDown(new(VirtualKey.B, 0x30));
        view.CharacterReceived('\ud83d', 0x30);
        Assert.IsEmpty(sink.Input);
        view.CharacterReceived('\ude00', 0x30);
        Assert.AreEqual("\x1b[66;48;55357;1;0;1_\x1b[66;48;56832;1;0;1_", sink.Input.Single().Bytes);
    }

    [TestMethod]
    public void KeypadDecimalKeepsLayoutTextInVtAndPhysicalIdentityInWin32AndKitty()
    {
        using var view = Open(out var sink);
        view.InputMode = TerminalInputMode.Win32WhenRequested;
        layout.Modifiers = KeyModifiers.NumLock;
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
        Assert.AreEqual("=,;\x1b[A\x1b[3~", string.Concat(sink.Input.Select(x => x.Bytes)));
    }

    [TestMethod]
    [DataRow(VirtualKey.Clear, 12)]
    [DataRow((VirtualKey)0xfe, 254)] // VK_OEM_CLEAR
    public void Win32ReportsSyntheticKeypadClearWithoutACharacterMessage(VirtualKey key, int vk)
    {
        using var view = Open(out var sink);
        view.InputMode = TerminalInputMode.Win32WhenRequested;
        sink.Binding.Write("\x1b[?9001h"u8);
        KeyStroke clear = new(key, 0);
        Assert.IsTrue(view.KeyDown(clear));
        Assert.HasCount(1, sink.Input);
        Assert.AreEqual($"\x1b[{vk};0;0;1;0;1_", sink.Input[0].Bytes);
        Assert.IsTrue(view.KeyUp(clear));
        Assert.HasCount(2, sink.Input);
        Assert.AreEqual($"\x1b[{vk};0;0;0;0;1_", sink.Input[1].Bytes);
    }

    private sealed class Sink(ITerminalViewBinding binding) : ITerminalByteSink
    {
        public ITerminalViewBinding Binding => binding;
        public List<(TerminalUserInputKind Kind, string Bytes)> Input { get; } = [];
        public string Replies = "";
        public void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind) => Input.Add((kind, Encoding.UTF8.GetString(bytes)));
        public void SendProtocolReply(ReadOnlySpan<byte> bytes) => Replies += Encoding.UTF8.GetString(bytes);
    }
}
