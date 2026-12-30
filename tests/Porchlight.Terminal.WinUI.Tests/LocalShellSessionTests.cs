using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Terminal.Playground;

namespace Porchlight.Terminal.WinUI.Tests;

[TestClass]
public class LocalShellSessionTests
{
    private static readonly TerminalGridSize Grid = new(24, 80);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReapFailureIsVisibleEvenAfterAnEarlierStreamFault(bool overflow)
    {
        var console = new ScriptedPseudoConsole { FailReap = true };
        var session = new LocalShellSession(Grid, new Output(), ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        session.SendUserInput("x"u8, TerminalUserInputKind.Keyboard);
        await console.Writing.Task.WaitAsync(Limit);
        if (overflow) session.SendUserInput(new byte[2 * 1024 * 1024], TerminalUserInputKind.Paste);
        await session.DisposeAsync().AsTask().WaitAsync(Limit);
        var exit = await session.Completion;
        Assert.AreEqual(LocalShellExitKind.Faulted, exit.Kind);
        Assert.IsTrue(exit.ReapFailed);
        Assert.IsInstanceOfType<TimeoutException>(exit.Error?.InnerException);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task StopBeforeLaunchDoesNotSpawnAChild(bool duringResolution, bool overflow)
    {
        var console = new ScriptedPseudoConsole();
        var output = new Output();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool resolved = false;
        void Pause()
        {
            paused.SetResult();
            resume.Task.WaitAsync(Limit).GetAwaiter().GetResult();
        }
        await using var session = new LocalShellSession(Grid, output, () =>
        {
            resolved = true;
            if (duringResolution) Pause();
            return ShellCommand.Probe();
        }, TerminalInputMode.Vt, () =>
        {
            if (!duringResolution) Pause();
            return console;
        });
        await paused.Task.WaitAsync(Limit);
        if (overflow) session.SendUserInput(new byte[2 * 1024 * 1024 + 1], TerminalUserInputKind.Paste);
        else _ = session.DisposeAsync();
        resume.SetResult();
        var exit = await session.Completion.WaitAsync(Limit);
        Assert.AreEqual(overflow ? LocalShellExitKind.Faulted : LocalShellExitKind.Stopped, exit.Kind);
        Assert.AreEqual(duringResolution, resolved);
        Assert.IsFalse(console.Started);
        Assert.IsTrue(console.Disposed && output.Detached);
        Assert.AreEqual(0, output.Completions);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StopAndFaultCancelStdinWithoutWaitingForAnInFlightResize(bool overflow)
    {
        var console = new ScriptedPseudoConsole();
        await using var session = new LocalShellSession(Grid, new Output(), ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        session.SendUserInput("blocked"u8, TerminalUserInputKind.Keyboard);
        await console.Writing.Task.WaitAsync(Limit);
        session.SendUserInput("queued"u8, TerminalUserInputKind.Paste);
        session.OnGridResized(new(30, 90));
        await console.Resizes.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        try
        {
            if (overflow) session.SendUserInput(new byte[2 * 1024 * 1024], TerminalUserInputKind.Paste);
            else _ = session.DisposeAsync();
            await console.WriteCancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            console.Writable.TrySetResult();
        }
        finally { console.AllowResize.Writer.TryWrite(true); }
        var exit = await session.Completion.WaitAsync(Limit);
        Assert.AreEqual(overflow ? LocalShellExitKind.Faulted : LocalShellExitKind.Stopped, exit.Kind);
        Assert.AreEqual(0, console.Input.Reader.Count);
    }

    [TestMethod]
    public async Task TooManySmallRecordsFaultWithoutThrowingOnTheUiThread()
    {
        var console = new ScriptedPseudoConsole();
        var session = new LocalShellSession(Grid, new Output(), ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        session.SendUserInput("x"u8, TerminalUserInputKind.Keyboard);
        await console.Writing.Task.WaitAsync(Limit);
        for (int i = 0; i < 4096; i++) session.SendUserInput("x"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual(4097L, session.Telemetry.KeyboardBytes);
        session.SendUserInput("x"u8, TerminalUserInputKind.Keyboard);
        Assert.AreEqual(LocalShellExitKind.Faulted, (await session.Completion.WaitAsync(Limit)).Kind);
        Assert.IsTrue(console.Terminated && console.Drained);
    }

    [TestMethod]
    public async Task NaturalExitReapsOrphansHoldingCloseAndStillDeliversTrailer()
    {
        var console = new ScriptedPseudoConsole { HoldClose = true };
        var output = new Output();
        var session = new LocalShellSession(Grid, output, ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        console.Exit(23);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 23), await session.Completion.WaitAsync(Limit));
        Assert.IsTrue(console.Terminated && console.Drained && output.Received);
        Assert.AreEqual(1, output.Completions);
    }

    [TestMethod]
    [DataRow(ShellFault.Start)]
    [DataRow(ShellFault.Surface)]
    [DataRow(ShellFault.Read)]
    [DataRow(ShellFault.Write)]
    public async Task FailureRetiresStreamAndReleasesResourcesWithoutEofOrReplay(ShellFault fault)
    {
        var output = new Output(fault);
        var console = new ScriptedPseudoConsole { Fault = fault };
        var session = new LocalShellSession(Grid, output, ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        console.Output("text"u8);
        console.Writable.TrySetResult();
        session.SendUserInput("abc"u8, TerminalUserInputKind.Keyboard);
        var exit = await session.Completion.WaitAsync(Limit);
        Assert.AreEqual(LocalShellExitKind.Faulted, exit.Kind);
        Assert.AreEqual(fault.ToString(), exit.Error?.Message);
        Assert.IsFalse(exit.ReapFailed);
        Assert.IsTrue(output.Detached && console.Disposed);
        if (fault != ShellFault.Start) Assert.IsTrue(console.Terminated);
        if (fault is ShellFault.Surface or ShellFault.Write) Assert.IsTrue(console.Drained);
        if (fault == ShellFault.Write) Assert.AreEqual(1, console.Input.Reader.Count);
        Assert.AreEqual(0, output.Completions);
    }

    [TestMethod]
    public async Task ReplyOverflowIncludesBlockedRecordAndFaultsRatherThanDroppingBytes()
    {
        var output = new Output();
        var console = new ScriptedPseudoConsole();
        var session = new LocalShellSession(Grid, output, ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        session.SendUserInput(new byte[2 * 1024 * 1024], TerminalUserInputKind.Paste);
        await console.Writing.Task.WaitAsync(Limit);
        Assert.Throws<IOException>(() => session.SendProtocolReply("reply"u8));
        var exit = await session.Completion.WaitAsync(Limit);
        Assert.AreEqual(LocalShellExitKind.Faulted, exit.Kind);
        Assert.IsFalse(exit.ReapFailed);
        Assert.IsTrue(output.Detached && console.Terminated && console.Disposed);
        Assert.AreEqual(0, output.Completions);
    }

    [TestMethod]
    public async Task ResizesDuringStartupAndDraggingCoalesceAndCloseWaitsForResize()
    {
        var console = new ScriptedPseudoConsole { HoldStartup = true };
        var session = new LocalShellSession(Grid, new Output(), ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        session.OnGridResized(new(29, 90));
        session.OnGridResized(new(30, 90));
        console.Starting.TrySetResult();
        Assert.AreEqual(new TerminalGridSize(30, 90), await console.Resizes.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        for (int i = 91; i <= 100; i++) session.OnGridResized(new(30, i));
        console.AllowResize.Writer.TryWrite(true);
        Assert.AreEqual(new TerminalGridSize(30, 100), await console.Resizes.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        var stopping = session.DisposeAsync();
        console.AllowResize.Writer.TryWrite(true);
        await stopping.AsTask().WaitAsync(Limit);
        Assert.IsFalse(console.ClosedDuringResize);
        Assert.AreEqual(2, session.Telemetry.ResizeCount);
        Assert.AreEqual(new TerminalGridSize(30, 100), session.Telemetry.LastGridSize);
    }

    private sealed class Output(ShellFault fault = ShellFault.None) : ITerminalViewBinding
    {
        public bool Detached { get; private set; }
        public int Completions { get; private set; }
        public bool Received { get; private set; }
        public void Dispose() => Detached = true;
        public void Write(ReadOnlySpan<byte> bytes)
        {
            if (fault == ShellFault.Surface) throw new IOException(fault.ToString());
            Received = true;
        }
        public void Complete() => Completions++;
        public void CommitInitialVt() => throw new NotSupportedException();
        public void Reset() => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task StopDetachesImmediatelyAndDrainsWithoutCompletingEvenWithBlockedStdin()
    {
        var output = new Output();
        var console = new ScriptedPseudoConsole();
        var session = new LocalShellSession(Grid, output, ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        session.SendUserInput("x"u8, TerminalUserInputKind.Keyboard);
        await console.Writing.Task.WaitAsync(Limit);
        var stopping = session.DisposeAsync();
        Assert.IsTrue(output.Detached);
        await session.DisposeAsync().AsTask().WaitAsync(Limit);
        await stopping;
        Assert.AreEqual(LocalShellExitKind.Stopped, (await session.Completion).Kind);
        Assert.IsTrue(console.Drained);
        Assert.IsFalse(output.Received);
        Assert.AreEqual(0, output.Completions);
        Assert.IsTrue(console.Terminated && console.Disposed);
    }

    [TestMethod]
    public async Task BlockedStdinDoesNotBlockRepliesOrUserInputAndShortWritesPreserveOrder()
    {
        using var surface = new SurfaceController(_ => { });
        var console = new ScriptedPseudoConsole();
        var session = surface.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.Probe, TerminalInputMode.Vt, () => console));
        session.SendUserInput("ab"u8, TerminalUserInputKind.Keyboard);
        await console.Writing.Task.WaitAsync(Limit);
        console.Output("\u001b[6n"u8);
        await console.Forwarded.Task.WaitAsync(Limit);
        session.SendUserInput("cd"u8, TerminalUserInputKind.Paste);
        Assert.AreEqual(6, session.Telemetry.ReplyBytes);
        Assert.AreEqual(6, session.Telemetry.LastReplyBytes);
        Assert.AreEqual(2, session.Telemetry.PasteBytes);
        Assert.AreEqual(2, session.Telemetry.KeyboardBytes);
        console.Writable.TrySetResult();
        foreach (byte expected in "ab\u001b[1;1Rcd"u8.ToArray())
            Assert.AreEqual(expected, await console.Input.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        console.Exit(0);
        await session.Completion.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task HostStopWhileCloseIsWaitingForDescendantsTerminatesImmediately()
    {
        var console = new ScriptedPseudoConsole { HoldClose = true };
        var output = new Output();
        var session = new LocalShellSession(Grid, output, ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        console.Exit(23);
        await console.Closing.Task.WaitAsync(Limit);
        await session.DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.IsTrue(console.Terminated && console.Drained && output.Detached);
        Assert.AreEqual(0, output.Completions);
        Assert.AreEqual(LocalShellExitKind.Stopped, (await session.Completion).Kind);
    }

    [TestMethod]
    public async Task NaturalExitStillFlushesOutputWhenCancelledWriteReportsBrokenPipe()
    {
        var output = new Output();
        var console = new ScriptedPseudoConsole { Fault = ShellFault.BrokenPipe };
        var session = new LocalShellSession(Grid, output, ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        session.SendUserInput("abc"u8, TerminalUserInputKind.Keyboard);
        await console.Writing.Task.WaitAsync(Limit);
        console.Exit(23);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 23), await session.Completion.WaitAsync(Limit));
        Assert.IsTrue(output.Received && console.Drained);
        Assert.AreEqual(1, output.Completions);
    }

    [TestMethod]
    public async Task NaturalExitCompletesExactlyOnceEvenWhenDisposedLater()
    {
        var output = new Output();
        var console = new ScriptedPseudoConsole();
        var session = new LocalShellSession(Grid, output, ShellCommand.Probe, TerminalInputMode.Vt, () => console);
        console.Exit(0);
        await session.Completion.WaitAsync(Limit);
        await session.DisposeAsync();
        Assert.AreEqual(1, output.Completions);
        Assert.IsFalse(output.Detached || console.Terminated);
    }

    [TestMethod]
    public async Task NaturalExitClosesWhileDrainingAndCompletesAfterTrailingOutput()
    {
        using var surface = new SurfaceController(_ => { });
        var console = new ScriptedPseudoConsole();
        var session = surface.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, ShellCommand.Probe, TerminalInputMode.Vt, () => console));
        int rows = surface.State.GridSize.Rows;
        console.Output("first\r\n"u8);
        for (int i = 1; i < rows; i++) console.Output("history\r\n"u8);
        console.Exit(23);
        var exit = await session.Completion.WaitAsync(Limit);
        Assert.AreEqual(new LocalShellExit(LocalShellExitKind.Exited, 23), exit);
        Assert.AreEqual(TerminalPhase.Ended, surface.State.Phase);
        Assert.AreEqual("trailer", surface.ReadViewportRow(rows - 1));
        surface.ScrollToTop();
        Assert.AreEqual("first", surface.ReadViewportRow(0));
        surface.ScrollToBottom();
        Assert.AreEqual("trailer", surface.ReadViewportRow(rows - 1));
        Assert.AreEqual(TerminalPhase.Ended, surface.State.Phase);
        Assert.IsTrue(console.Disposed);
    }
}
