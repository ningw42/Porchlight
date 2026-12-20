using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.Core.Tests;

static class AttachmentPeer
{
    internal static object Child(string address = "t8", string parent = Peer.Address) => new { address, state = "live", parent };

    internal static async Task<IMultiplexer> OpenMultiplexer(this Peer peer, object[] terminals, bool remote = false) =>
        new HerdrCoreMultiplexer(await peer.OpenSnapshot(terminals, docs: false, remote: remote));

    internal static TerminalSessionId SessionId(this IMultiplexer mux, string address = Peer.Address) =>
        mux.CurrentSnapshot.Sessions.Values.Single(t => t.DisplayLocator == address).Id;

    internal static string?[] BackstageLocators(this MultiplexerSnapshot snapshot, TerminalSessionId pane) =>
        snapshot.Backstage.Where(b => b.OriginPaneSessionId == pane)
            .Select(b => snapshot.Sessions[b.SessionId].DisplayLocator).ToArray();

    internal static Func<Task<MultiplexerSnapshot>> Observe(this IMultiplexer mux)
    {
        var signals = System.Threading.Channels.Channel.CreateUnbounded<MultiplexerSnapshot>();
        mux.SnapshotChanged += () => signals.Writer.TryWrite(mux.CurrentSnapshot);
        return () => signals.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
    }

    internal static async Task<ITerminalAttachment> Attach(this Peer peer, IMultiplexer mux, ITerminalOutput? output = null,
        string address = Peer.Address, uint channel = 4)
    {
        var lease = mux.Attach(mux.SessionId(address), new(24, 80), output ?? new TestOutput());
        await peer.Attached((await peer.Request("terminal.attach")).Id, channel, address);
        Assert.IsTrue(await lease.Ready.WaitAsync(TimeSpan.FromSeconds(5)));
        return lease;
    }

    internal static async Task Detach(this Peer peer, ITerminalAttachment lease, uint channel)
    {
        var close = lease.DisposeAsync();
        Assert.IsTrue(lease.IsEnding);
        Assert.IsEmpty(await peer.Expect(channel, 2));
        await peer.Write(channel, 2, []);
        await close.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Detached, null), await lease.Completion);
    }
}

sealed class TestOutput(Action<ReadOnlySpan<byte>>? onWrite = null, Action? onEnd = null) : ITerminalOutput
{
    public List<byte> Bytes { get; } = [];
    public int Flushes { get; private set; }
    public void Write(ReadOnlySpan<byte> bytes)
    {
        Assert.IsFalse(bytes.IsEmpty);
        Bytes.AddRange(bytes);
        onWrite?.Invoke(bytes);
    }
    public void EndOfStream()
    {
        Flushes++;
        onEnd?.Invoke();
    }
}

sealed class CallbackGate : IDisposable
{
    readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ManualResetEventSlim release = new();
    internal Task Entered => entered.Task;
    internal void Block()
    {
        entered.TrySetResult();
        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
    }
    internal void Release() => release.Set();
    public void Dispose() => release.Dispose();
}

public enum OutputFailure { None, FirstWrite, SecondWrite, Flush }

// Stall the first delivery while the peer queues DATA, CLOSE or transport loss.
sealed class BlockedOutput(OutputFailure failOn = OutputFailure.None) : ITerminalOutput, IDisposable
{
    readonly CallbackGate gate = new();
    int writes;
    internal Task Entered => gate.Entered;
    internal List<byte> Bytes { get; } = [];
    internal int Flushes { get; private set; }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        gate.Block();
        Bytes.AddRange(bytes);
        writes++;
        if (writes == 1 && failOn == OutputFailure.FirstWrite || writes == 2 && failOn == OutputFailure.SecondWrite)
            throw new InvalidOperationException("private");
    }

    public void EndOfStream()
    {
        Flushes++;
        if (failOn == OutputFailure.Flush) throw new InvalidOperationException("private");
    }

    internal void Release() => gate.Release();
    public void Dispose() => gate.Dispose();
}
