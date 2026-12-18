using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class RenderFailureTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    static readonly SessionEnd RenderFailure = new(EndKind.Disconnected, "Could not render terminal output. Reselect it to reconnect.");

    static async Task<TerminalAttachment> AttachRenderer(Peer p, CoreSession s, BlockedRenderer renderer,
        AttachmentRole role = AttachmentRole.Workspace, string? failOn = "first")
    {
        var address = role == AttachmentRole.Workspace ? "t8" : "t6";
        var lease = s.Attach(new(s.Identity.Id, address), 24, 80, chars => {
            renderer.Render(chars);
            if (failOn != null && chars.AsSpan().SequenceEqual(failOn)) throw new InvalidOperationException();
        }, role);
        await p.Attached((await p.Request("terminal.attach")).Id, 5, address);
        Assert.IsTrue(await lease.Accepted.WaitAsync(Limit));
        return lease;
    }

    static async Task QueueOutput(Peer p, BlockedRenderer renderer)
    {
        await p.Write(5, 0, "first"u8.ToArray());
        await renderer.Entered.WaitAsync(Limit);
        await p.Write(5, 0, [.. "second"u8, 0xe2]);
    }

    static async Task StartExitDrain(Peer p, BlockedRenderer renderer, string reason = "exited")
    {
        await QueueOutput(p, renderer);
        await p.Write(5, 2, JsonSerializer.SerializeToUtf8Bytes(new { reason }));
        await p.Fence();
    }

    static async Task CheckSibling(Peer p, TerminalAttachment sibling, StringBuilder text)
    {
        await p.Write(4, 0, "live"u8.ToArray());
        await p.Credit(4, 4); // No redundant CLOSE or late CREDIT on channel 5.
        Assert.AreEqual("live", text.ToString());
        sibling.Input("key"u8);
        CollectionAssert.AreEqual("key"u8.ToArray(), await p.Expect(4, 0));
    }

    [TestMethod]
    [DataRow(AttachmentRole.Workspace, "exited", "first", "first")]
    [DataRow(AttachmentRole.Auxiliary, "killed", "first", "first")]
    [DataRow(AttachmentRole.Workspace, "killed", "second", "firstsecond")]
    [DataRow(AttachmentRole.Auxiliary, "exited", "\uFFFD", "firstsecond\uFFFD")]
    public async Task FailedExitDrainDisconnectsOnlyTheFailingAttachment(AttachmentRole role, string reason, string failOn, string expected)
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        var child = new { address = "t6", state = "live", parent = Peer.Address };
        var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8"), child], docs: false);
        var text = new StringBuilder();
        var sibling = await p.Attach(s, chars => text.Append(chars));
        var lease = await AttachRenderer(p, s, renderer, role, failOn);
        try
        {
            await StartExitDrain(p, renderer, reason);
            Assert.IsTrue(lease.Detaching);
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(RenderFailure, await lease.Completion.WaitAsync(Limit));
        Assert.AreEqual(expected, renderer.Text);
        await CheckSibling(p, sibling, text);
        await p.Detach(sibling, 4);
        await s.DisposeAsync();
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task LiveFailureCompletesBeforeCloseButReservesTheChannelUntilAcknowledged(bool exit)
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        var text = new StringBuilder();
        var sibling = await p.Attach(s, chars => text.Append(chars));
        var lease = await AttachRenderer(p, s, renderer);
        try
        {
            await QueueOutput(p, renderer);
            await p.Fence();
        }
        finally { renderer.Release(); }
        Assert.IsEmpty(await p.Expect(5, 2));
        Assert.AreEqual(RenderFailure, await lease.Completion.WaitAsync(Limit));
        Assert.IsTrue(lease.Detaching);
        var target = new TerminalRef(s.Identity.Id, "t8");
        Assert.ThrowsExactly<CoreException>(() => s.Attach(target, 24, 80, _ => { }));
        lease.Input("stale"u8);
        await p.Write(5, 0, "late"u8.ToArray());
        await CheckSibling(p, sibling, text);
        await p.Write(5, 2, exit ? "{\"reason\":\"exited\"}"u8.ToArray() : []);
        await p.Fence();
        Assert.AreEqual("first", renderer.Text);
        Assert.AreEqual(RenderFailure, await lease.Completion);
        var next = s.Attach(target, 24, 80, _ => { });
        await p.Attached((await p.Request("terminal.attach")).Id, 5, "t8");
        Assert.IsTrue(await next.Accepted.WaitAsync(Limit));
        await p.Detach(next, 5);
        await p.Detach(sibling, 4);
        await s.DisposeAsync();
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, true)]
    public async Task EarlierRetirementWinsWhenCallbackThrows(bool writeBackup, bool lateClose)
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        var sibling = await p.Attach(s, _ => { });
        var lease = await AttachRenderer(p, s, renderer);
        try
        {
            await QueueOutput(p, renderer);
            if (writeBackup) lease.Input(new byte[(16 << 20) + 1]); // Larger than the entire outbox.
            else _ = lease.DisposeAsync();
            Assert.IsEmpty(await p.Expect(5, 2));
            p.Clock.Advance(TimeSpan.FromSeconds(2)); // Sibling keeps the pipe alive.
            if (lateClose) await p.Write(5, 2, "{\"reason\":\"killed\"}"u8.ToArray());
            await p.Fence();
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        var end = await lease.Completion.WaitAsync(Limit);
        Assert.AreEqual(EndKind.Disconnected, end.Kind);
        StringAssert.Contains(end.Message, writeBackup ? "Output to the terminal backed up" : "Detach was not confirmed");
        Assert.AreEqual("first", renderer.Text);
        if (!lateClose) await p.Write(5, 2, []);
        await p.Detach(sibling, 4);
        await s.DisposeAsync();
    }

    [TestMethod]
    public async Task GatewayLossWinsOverCallbackFailureDuringExitDrain()
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        await using var s = await p.OpenSnapshot([Peer.Owned("t8")], docs: false);
        var lease = await AttachRenderer(p, s, renderer);
        SessionEnd loss;
        try
        {
            await StartExitDrain(p, renderer);
            p.Dispose();
            loss = await s.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
            Assert.IsFalse(s.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(loss, await lease.Completion.WaitAsync(Limit));
        Assert.AreEqual("first", renderer.Text);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task GracefulShutdownJoinsAnAlreadyPendingExitDrain(bool fail)
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        var s = await p.OpenSnapshot([Peer.Owned("t8")], docs: false);
        var lease = await AttachRenderer(p, s, renderer, failOn: fail ? "second" : null);
        Task shutdown;
        try
        {
            await StartExitDrain(p, renderer);
            shutdown = s.DisposeAsync().AsTask();
            Assert.AreEqual(EndKind.Detached, (await s.GatewayEnded.WaitAsync(Limit)).Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
            Assert.IsFalse(shutdown.IsCompleted);
        }
        finally { renderer.Release(); }
        await shutdown.WaitAsync(Limit);
        Assert.AreEqual(fail ? RenderFailure : new SessionEnd(EndKind.Exited, "Program exited."), await lease.Completion.WaitAsync(Limit));
        Assert.AreEqual(fail ? "firstsecond" : "firstsecond\uFFFD", renderer.Text);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task FailureAfterLocalDetachPreservesTheCrossingClose(bool exit)
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        await using var s = await p.OpenSnapshot([Peer.Owned("t8")], docs: false);
        var lease = await AttachRenderer(p, s, renderer);
        try
        {
            await QueueOutput(p, renderer);
            _ = lease.DisposeAsync();
            Assert.IsEmpty(await p.Expect(5, 2));
            await p.Write(5, 2, exit ? "{\"reason\":\"killed\"}"u8.ToArray() : []);
            await p.Fence();
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        var end = await lease.Completion.WaitAsync(Limit);
        if (exit) Assert.AreEqual(EndKind.Exited, end.Kind);
        else Assert.IsTrue(end.IsLocalDetach);
        Assert.AreEqual("first", renderer.Text);
        await p.Fence();
    }

    [TestMethod]
    public async Task CreditWindowIncludesTheBlockedFrameAndFailsClosedOnOverflow()
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        var s = await p.OpenSnapshot([Peer.Owned("t8")], docs: false);
        var lease = await AttachRenderer(p, s, renderer);
        SessionEnd loss;
        try
        {
            await p.Write(5, 0, "first"u8.ToArray());
            await renderer.Entered.WaitAsync(Limit);
            await p.Write(5, 0, new byte[(256 << 10) - 5]);
            await p.Fence(); // The entire window fits, but no bytes have been credited yet.
            await p.Write(5, 0, [65]);
            loss = await s.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(loss, await lease.Completion.WaitAsync(Limit));
        Assert.AreEqual("first", renderer.Text);
        await s.DisposeAsync();
    }

    [TestMethod]
    public async Task LiveFailureDropsCreditQueuedBehindBlockedInput()
    {
        using var p = new Peer();
        await using var s = await p.Connect();
        var lease = await p.Attach(s, chars => {
            if (chars.AsSpan().SequenceEqual("fail")) throw new InvalidOperationException();
        });
        byte[] bulk = new byte[1 << 20];
        lease.Input(bulk);
        Assert.AreEqual((4u, (byte)0, bulk.Length), await p.ReadHeader()); // Hold the writer in the payload.
        await p.Write(4, 0, "ok"u8.ToArray());
        await p.Write(4, 0, "fail"u8.ToArray());
        Assert.AreEqual(RenderFailure, await lease.Completion.WaitAsync(Limit));
        await p.ReadPayload(bulk.Length);
        Assert.IsEmpty(await p.Expect(4, 2)); // No stale CREDIT for "ok" before CLOSE.
        await p.Write(4, 2, []);
        await p.Fence();
    }

    [TestMethod]
    public async Task PeerLossWhileShutdownAwaitsASiblingAckInterruptsExitDrain()
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        var sibling = await p.Attach(s, _ => { });
        var lease = await AttachRenderer(p, s, renderer, failOn: null);
        SessionEnd loss;
        try
        {
            await StartExitDrain(p, renderer);
            _ = s.DisposeAsync();
            Assert.IsEmpty(await p.Expect(4, 2));
            p.Dispose(); // Drop the gateway instead of acknowledging the sibling's CLOSE.
            loss = await s.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsTrue(sibling.Completion.IsCompleted);
            Assert.AreEqual(loss, await sibling.Completion);
            Assert.IsFalse(lease.Completion.IsCompleted);
            Assert.IsFalse(s.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(loss, await lease.Completion.WaitAsync(Limit));
        Assert.AreEqual("first", renderer.Text);
    }
}
