using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class ConPtyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [TestMethod]
    [DataRow(40000, 80, typeof(ArgumentOutOfRangeException))]
    [DataRow(24, 40000, typeof(ArgumentOutOfRangeException))]
    [DataRow(24, 80, typeof(System.ComponentModel.Win32Exception))]
    public async Task InvalidSizeOrFailedLaunchRetiresTheBinding(int rows, int columns, Type expectedError)
    {
        using var surface = new SurfaceController(_ => { });
        await using var session = surface.Connect(TerminalStreamKind.Empty, (_, binding) =>
            new LocalShellSession(new(rows, columns), binding, () => $"{Guid.NewGuid():N}.exe", TerminalInputMode.Vt));
        var result = await session.Completion.WaitAsync(Limit);
        Assert.AreEqual(LocalShellExitKind.Faulted, result.Kind);
        Assert.IsInstanceOfType(result.Error, expectedError);
        Assert.AreEqual(TerminalPhase.Ended, surface.State.Phase);
    }

    [TestMethod]
    public async Task StopReapsRootAndIndependentDescendant()
    {
        using var surface = new SurfaceController(_ => { });
        await using var session = surface.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.Probe, TerminalInputMode.Vt));
        var grid = surface.State.GridSize;
        WaitForRow(surface, session, $"READY {grid.Columns}x{grid.Rows}");
        session.SendUserInput("d"u8, TerminalUserInputKind.Keyboard);
        int rootId = 0, childId = 0;
        Assert.IsTrue(SpinWait.SpinUntil(() =>
            surface.ReadViewportRow(0).Split(' ') is ["TREE", var parent, var descendant, "END"] &&
            int.TryParse(parent, out rootId) && int.TryParse(descendant, out childId), Limit));
        using var root = System.Diagnostics.Process.GetProcessById(rootId);
        using var child = System.Diagnostics.Process.GetProcessById(childId);
        Assert.IsFalse(root.HasExited || child.HasExited);
        await session.DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.AreEqual(LocalShellExitKind.Stopped, (await session.Completion).Kind);
        Assert.IsTrue(root.HasExited && child.HasExited, "Disposal must join the job tree.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task KeyboardProbeReceivesWin32AndKittyEventsThenTwoFocusCycles(bool numLock)
    {
        var layout = new FakeKeyboardLayout { State = numLock ? KeyboardState.NumLock : 0 };
        using var view = new SurfaceController(_ => { }, keyboardLayout: layout)
            { HasFocus = true, IsWindowActive = true };
        await using var session = view.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.KeyboardProbe, TerminalInputMode.Win32WhenRequested));
        void Type(string mode)
        {
            WaitForRow(view, session, mode + " READY");
            KeyStroke key = new(Windows.System.VirtualKey.K, 0x25);
            view.KeyDown(key);
            view.CharacterReceived('k', 0x25);
            WaitForRow(view, session, mode + " PRESS");
            view.KeyDown(key with { WasDown = true });
            view.CharacterReceived('k', 0x25);
            WaitForRow(view, session, mode + " REPEAT");
            view.KeyUp(key);
        }
        Type("WIN32");
        Type("KITTY");
        WaitForRow(view, session, "FOCUS READY");
        var keyboard = session.Telemetry.KeyboardBytes;
        view.IsHidden = true;
        WaitForRow(view, session, "HIDDEN");
        view.IsHidden = false;
        WaitForRow(view, session, "VISIBLE");
        view.IsInputEnabled = false;
        WaitForRow(view, session, "COVERED");
        view.IsInputEnabled = true;
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 0), await session.Completion.WaitAsync(Limit));
        Assert.AreEqual("FOCUS DONE", view.ReadViewportRow(0));
        Assert.AreEqual(keyboard, session.Telemetry.KeyboardBytes);
        Assert.AreEqual(12L, session.Telemetry.FocusBytes);
    }

    [TestMethod]
    public async Task CompositionProbeReceivesOnlyCommitsAndPassedKeysInDispatchOrder()
    {
        var ui = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var ime = new ScriptedCompositionPlatform();
        using var view = new SurfaceController(ui.Enqueue, keyboardLayout: new FakeKeyboardLayout(), compositionPlatform: ime)
            { HasFocus = true, IsWindowActive = true };
        await using var session = view.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.CompositionProbe, TerminalInputMode.Win32WhenRequested));
        WaitForRow(view, session, "IME READY");
        Assert.IsTrue(view.State.InputModes.HasFlag(TerminalInputModes.Win32Input));
        var context = ime.Current;
        context.Start();
        context.Edit("にほん", (0, 3));
        context.CompleteAsync();
        KeyStroke enter = new(Windows.System.VirtualKey.Enter, 0x1c);
        view.KeyDown(enter);
        context.End();
        context.Edit("日本");
        view.KeyUp(enter);
        context.CompleteAsync(); // the async grant after the successful flush
        context.Start();
        context.Edit("한ㄱ", (1, 2));
        context.CompleteAsync();
        context.End();
        context.Edit(""); // cancel only the unsettled suffix
        KeyStroke right = new(Windows.System.VirtualKey.Right, 0x4d, true);
        view.KeyDown(right);
        view.KeyUp(right);
        context.Edit("字");
        context.Result = new(0, -1);
        view.KeyDown(right);
        context.CompleteAsync();
        view.CharacterReceived('字', 0);
        Assert.AreEqual(TerminalPasteStatus.Sent, view.TryPaste("!").Status);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 0), await session.Completion.WaitAsync(Limit));
        Assert.AreEqual("IME DONE", view.ReadViewportRow(0));
        // ConPTY translates the three physical records into two VT arrows.
        int physical = "\x1b[39;77;0;1;256;1_".Length;
        Assert.AreEqual(15L + 3 * physical, session.Telemetry.KeyboardBytes);
        Assert.AreEqual(1L, session.Telemetry.PasteBytes);
    }

    [TestMethod]
    public async Task MouseReportsReachRawVtWithoutCorruptingTheLegacyBoundary()
    {
        using var view = MouseView();
        await using var session = view.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.MouseProbe, TerminalInputMode.Win32WhenRequested));
        WaitForRow(view, session, "LEGACY READY");
        Click(view, 95);
        Click(view, 96, suppressed: true);
        Click(view, 3); // The child's next bytes must be this sentinel, not a replacement character.
        WaitForRow(view, session, "UTF8 READY");
        Click(view, 96);
        WaitForRow(view, session, "SGR READY");
        Assert.IsTrue(view.State.InputModes.HasFlag(TerminalInputModes.Win32Input));
        Click(view, 96);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 0), await session.Completion.WaitAsync(Limit));
        Assert.AreEqual("MOUSE DONE", view.ReadViewportRow(0));
        Assert.AreEqual(58L, session.Telemetry.PointerBytes);
        Assert.AreEqual(0L, session.Telemetry.KeyboardBytes);
        Assert.AreEqual(0L, session.Telemetry.PasteBytes);
    }

    [TestMethod]
    public async Task InteractiveMouseProbeShowsSgrReportsWithoutEchoingTypedText()
    {
        using var view = MouseView();
        await using var session = view.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.InteractiveMouseProbe, TerminalInputMode.Vt));
        WaitForRow(view, session, "SGR MOUSE READY");
        Assert.IsTrue(view.State.InputModes.HasFlag(TerminalInputModes.MouseTracking));
        Assert.AreEqual(9L, session.Telemetry.ReplyBytes);
        session.SendUserInput("abc"u8, TerminalUserInputKind.Keyboard);
        Click(view, 4);
        WaitForRow(view, session, "1 ESC[<0;4;2M", 2);
        WaitForRow(view, session, "2 ESC[<0;4;2m", 3);
        session.SendUserInput("q"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 0), await session.Completion.WaitAsync(Limit));
        Assert.AreEqual("MOUSE DONE", view.ReadViewportRow(0));
        Assert.AreEqual(18L, session.Telemetry.PointerBytes);
        Assert.AreEqual(4L, session.Telemetry.KeyboardBytes);
        for (int row = 0; row < view.State.GridSize.Rows; row++)
            Assert.IsFalse(view.ReadViewportRow(row).Contains("abc"));
    }

    [TestMethod]
    public async Task SgrPressAndReleaseReachWin32MouseRecords()
    {
        using var view = MouseView();
        await using var session = view.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.Win32MouseProbe, TerminalInputMode.Win32WhenRequested));
        WaitForRow(view, session, "WIN32 MOUSE READY");
        Click(view, 4);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 0), await session.Completion.WaitAsync(Limit));
        Assert.AreEqual("WIN32 MOUSE DONE", view.ReadViewportRow(0));
        Assert.AreEqual(18L, session.Telemetry.PointerBytes);
    }

    private static SurfaceController MouseView()
    {
        var view = new SurfaceController(_ => { }, pointerPlatform: new FakePointerPlatform());
        view.SetViewport(new(800, 480, 1, 1));
        var (width, height) = view.State.CellSize;
        view.SetViewport(new(120 * width, 24 * height, 1, 1));
        Assert.AreEqual(new TerminalGridSize(24, 120), view.State.GridSize);
        return view;
    }

    private static void Click(SurfaceController view, int column, bool suppressed = false)
    {
        var (width, height) = view.State.CellSize;
        var point = new PointerPosition((column - 0.5) * width, 1.5 * height);
        bool captured = false;
        Assert.IsTrue(view.PointerPressed(new(1, point, NativeMethods.PointerButtons.Left), () => { }, () =>
        {
            captured = true;
            return new PointerLease(() => captured = false);
        }));
        Assert.AreEqual(!suppressed, captured);
        Assert.AreEqual(!suppressed, view.PointerUpdated(new(1, point), isRelease: true));
        Assert.IsFalse(captured);
    }

    [TestMethod]
    public async Task ChildQueriesMeasuredSizeAndPlacesKittyPngBeforeAndAfterResize()
    {
        var ui = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var display = new HeadlessPresentation();
        using var surface = new SurfaceController(ui.Enqueue, display);
        Viewport viewport = new(801, 481, 1, 1);
        surface.SetViewport(viewport);
        await using var session = surface.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.Probe, TerminalInputMode.Vt));
        var grid = surface.State.GridSize;
        WaitForRow(surface, session, $"READY {grid.Columns}x{grid.Rows}");

        void CheckImage()
        {
            var state = surface.State;
            var (cw, ch) = state.CellSize;
            var size = $"SIZE {state.GridSize.Columns}x{state.GridSize.Rows} {cw}x{ch}";
            session.SendUserInput("i"u8, TerminalUserInputKind.Keyboard);
            WaitForRow(surface, session, size, 5);
            while (ui.TryDequeue(out var callback)) callback();
            display.Tick();
            Assert.AreEqual("BEFORE", surface.ReadViewportRow(0));
            Assert.AreEqual("AFTER", surface.ReadViewportRow(4));
            int stride = (int)viewport.WidthPx;
            for (int y = (int)ch; y < 4 * ch; y++)
                Assert.IsFalse(display.Pixels.AsSpan(y * stride, 8 * (int)cw).ContainsAnyExcept(0xffff0000u));
            Assert.AreEqual(24 * (int)cw * (int)ch, display.Pixels.Count(pixel => pixel == 0xffff0000u));
        }

        CheckImage();
        viewport = new(960, 721, 1.5f, 1.5f);
        surface.SetViewport(viewport);
        var resized = surface.State.GridSize;
        Assert.AreNotEqual(grid, resized);
        Assert.IsTrue(SpinWait.SpinUntil(() => session.Telemetry.LastGridSize == resized, Limit));
        CheckImage();
        session.SendUserInput("q"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 23), await session.Completion.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task ProbeRoundTripsEncodedInputResizeAndAlternateScreenBeforeNaturalExit()
    {
        using var surface = new SurfaceController(_ => { });
        surface.HasFocus = surface.IsWindowActive = true;
        surface.SetViewport(new(800, 480, 1, 1));
        var grid = surface.State.GridSize;
        await using var session = surface.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.Probe, TerminalInputMode.Vt));
        WaitForRow(surface, session, $"READY {grid.Columns}x{grid.Rows}");
        // OpenConsole requests primary device attributes before launching the child.
        long startup = "\x1b[?62;22c"u8.Length;
        Assert.AreEqual(startup, session.Telemetry.ReplyBytes);
        Assert.IsTrue(surface.CharacterReceived('k', 0));
        WaitForRow(surface, session, "KEY k");
        Assert.AreEqual(startup + 5, session.Telemetry.ReplyBytes);
        Assert.AreEqual(1L, session.Telemetry.KeyboardBytes);
        var refused = surface.TryPaste(Specimen.UnsafePaste);
        Assert.IsNotNull(refused.Confirmation);
        refused.Confirmation.Dismiss();
        // The child must see the plain sentinel next, with no prefix from the refused paste.
        Assert.AreEqual(TerminalPasteStatus.Sent, surface.TryPaste("Porchlight").Status);
        WaitForRow(surface, session, "PASTE plain");
        Assert.AreEqual(10L, session.Telemetry.PasteBytes);
        Assert.AreEqual(TerminalPasteStatus.Sent, surface.TryPaste("Porchlight").Status);
        WaitForRow(surface, session, "PASTE bracketed");
        Assert.AreEqual(32L, session.Telemetry.PasteBytes);
        var approved = surface.TryPaste(Specimen.UnsafePaste);
        Assert.IsNotNull(approved.Confirmation);
        Assert.AreEqual(TerminalPasteStatus.Sent, approved.Confirmation.TryConfirm().Status);
        WaitForRow(surface, session, "PASTE approved");
        Assert.AreEqual(40L, session.Telemetry.PasteBytes);
        Assert.AreEqual(startup + 5, session.Telemetry.ReplyBytes);
        Assert.IsTrue(surface.CharacterReceived('a', 0));
        WaitForRow(surface, session, $"ALT {grid.Columns}x{grid.Rows}");
        Assert.AreEqual(TerminalActiveScreen.Alternate, surface.State.ActiveScreen);
        surface.SetViewport(new(900, 480, 1, 1));
        var larger = surface.State.GridSize;
        Assert.AreNotEqual(grid, larger);
        Assert.IsTrue(SpinWait.SpinUntil(() => session.Telemetry.LastGridSize == larger, Limit));
        Assert.IsTrue(surface.CharacterReceived('r', 0));
        WaitForRow(surface, session, $"RESIZED {larger.Columns}x{larger.Rows}");
        Assert.IsTrue(surface.CharacterReceived('b', 0));
        WaitForRow(surface, session, "PASTE approved");
        Assert.AreEqual(TerminalActiveScreen.Primary, surface.State.ActiveScreen);
        Assert.AreEqual("PRIMARY sentinel", surface.ReadViewportRow(2));
        Assert.IsTrue(surface.CharacterReceived('q', 0));
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 23), await session.Completion.WaitAsync(Limit));
        Assert.AreEqual(TerminalPhase.Ended, surface.State.Phase);
        Assert.AreEqual("DONE", surface.ReadViewportRow(0));
        surface.ScrollToTop();
        Assert.AreEqual("0001 history", surface.ReadViewportRow(0));
    }

    private static void WaitForRow(SurfaceController surface, LocalShellSession session, string expected, int row = 0)
    {
        // Keep the test on the controller's UI thread until the last input.
        if (SpinWait.SpinUntil(() => surface.ReadViewportRow(row) == expected || session.Completion.IsCompleted, Limit)
            && surface.ReadViewportRow(row) == expected) return;
        var rows = Enumerable.Range(0, surface.State.GridSize.Rows).Select(surface.ReadViewportRow);
        Assert.Fail($"Expected {expected}; {session.Telemetry}; {surface.State}; " +
            (session.Completion.IsCompleted ? session.Completion.Result.ToString() : "running") + "\n" + string.Join("\n", rows));
    }
}
