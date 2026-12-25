using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class AttachmentDrainTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    static readonly AttachmentEnd RenderFailure = new(AttachmentEndKind.Disconnected, "Could not render terminal output. Reselect it to reconnect.");

    static void CheckDelivery(BlockedOutput renderer, bool trailing, bool flushed)
    {
        byte[] expected = trailing ? [.. "firstsecond"u8, 0xe2] : "first"u8.ToArray();
        CollectionAssert.AreEqual(expected, renderer.Bytes);
        Assert.AreEqual(flushed ? 1 : 0, renderer.Flushes);
    }

    static async Task QueueOutput(Peer p, BlockedOutput renderer)
    {
        await p.Write(5, 0, "first"u8.ToArray());
        await renderer.Entered.WaitAsync(Limit);
        await p.Write(5, 0, [.. "second"u8, 0xe2]);
    }

    static async Task StartExitDrain(Peer p, BlockedOutput renderer, string reason = "exited")
    {
        await QueueOutput(p, renderer);
        await p.Write(5, 2, JsonSerializer.SerializeToUtf8Bytes(new { reason }));
        await p.Fence();
    }

    static async Task CheckSibling(Peer p, ITerminalAttachment sibling, TestOutput output)
    {
        await p.Write(4, 0, "live"u8.ToArray());
        await p.Credit(4, 4); // No redundant CLOSE or late CREDIT on channel 5.
        CollectionAssert.AreEqual("live"u8.ToArray(), output.Bytes);
        output.Bytes.Clear();
        sibling.SendInput("key"u8);
        CollectionAssert.AreEqual("key"u8.ToArray(), await p.Expect(4, 0));
    }

    [TestMethod]
    [DataRow("t8", "exited", OutputFailure.FirstWrite)]
    [DataRow("t6", "killed", OutputFailure.FirstWrite)]
    [DataRow("t8", "killed", OutputFailure.SecondWrite)]
    [DataRow("t6", "exited", OutputFailure.Flush)]
    public async Task FailedExitDrainDisconnectsOnlyTheFailingAttachment(string address, string reason, OutputFailure failOn)
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput(failOn);
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned("t8"), AttachmentPeer.Child("t6")]);
        var output = new TestOutput();
        var sibling = await p.Attach(mux, output);
        var lease = await p.Attach(mux, renderer, address, channel: 5);
        try
        {
            await StartExitDrain(p, renderer, reason);
            Assert.IsTrue(lease.IsEnding);
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(RenderFailure, await lease.Completion.WaitAsync(Limit));
        CheckDelivery(renderer, trailing: failOn != OutputFailure.FirstWrite, flushed: failOn == OutputFailure.Flush);
        await CheckSibling(p, sibling, output);
        await p.Detach(sibling, 4);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task LiveFailureCompletesBeforeCloseButReservesTheChannelUntilAcknowledged(bool exit)
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput(OutputFailure.FirstWrite);
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned("t8")]);
        var output = new TestOutput();
        var sibling = await p.Attach(mux, output);
        var lease = await p.Attach(mux, renderer, "t8", channel: 5);
        try
        {
            await QueueOutput(p, renderer);
            await p.Fence();
        }
        finally { renderer.Release(); }
        Assert.IsEmpty(await p.Expect(5, 2));
        Assert.AreEqual(RenderFailure, await lease.Completion.WaitAsync(Limit));
        Assert.IsTrue(lease.IsEnding);
        var denied = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        Assert.AreEqual(AttachmentEndKind.Unavailable, (await denied.Completion.WaitAsync(Limit)).Kind);
        lease.SendInput("stale"u8);
        await p.Write(5, 0, "late"u8.ToArray());
        await CheckSibling(p, sibling, output);
        await p.Write(5, 2, exit ? "{\"reason\":\"exited\"}"u8.ToArray() : []);
        await p.Fence();
        CheckDelivery(renderer, trailing: false, flushed: false);
        Assert.AreEqual(RenderFailure, await lease.Completion);
        await CheckSibling(p, sibling, output);
        var next = await p.Attach(mux, address: "t8", channel: 5);
        await p.Detach(next, 5);
        await p.Detach(sibling, 4);
    }

    [TestMethod]
    public async Task LastHealthyDetachPreservesTheStrandedRenderFailure()
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned("t8")]);
        var sibling = await p.Attach(mux);
        var failed = await p.Attach(mux, new TestOutput(_ => throw new InvalidOperationException()), "t8", channel: 5);
        await p.Write(5, 0, [65]);
        Assert.IsEmpty(await p.Expect(5, 2));
        Assert.AreEqual(RenderFailure, await failed.Completion.WaitAsync(Limit));
        p.Clock.Advance(TimeSpan.FromSeconds(2));
        var next = mux.Observe();
        await p.Detach(sibling, 4);
        Assert.AreEqual(RenderFailure.Message, (await next()).Status);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, true)]
    public async Task EarlierRetirementWinsWhenCallbackThrows(bool writeBackup, bool lateClose)
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput(OutputFailure.FirstWrite);
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned("t8")]);
        var sibling = await p.Attach(mux);
        var lease = await p.Attach(mux, renderer, "t8", channel: 5);
        try
        {
            await QueueOutput(p, renderer);
            if (writeBackup) lease.SendInput(new byte[(16 << 20) + 1]); // Larger than the entire outbox.
            else _ = lease.DisposeAsync();
            Assert.IsEmpty(await p.Expect(5, 2));
            p.Clock.Advance(TimeSpan.FromSeconds(2)); // Sibling keeps the pipe alive.
            if (lateClose) await p.Write(5, 2, "{\"reason\":\"killed\"}"u8.ToArray());
            await p.Fence();
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        var end = await lease.Completion.WaitAsync(Limit);
        Assert.AreEqual(AttachmentEndKind.Disconnected, end.Kind);
        StringAssert.Contains(end.Message, writeBackup ? "Output to the terminal backed up" : "Detach was not confirmed");
        CheckDelivery(renderer, trailing: false, flushed: false);
        if (!lateClose) await p.Write(5, 2, []);
        await p.Detach(sibling, 4);
    }

    [TestMethod]
    public async Task GatewayLossWinsOverCallbackFailureDuringExitDrain()
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput(OutputFailure.FirstWrite);
        var session = await p.OpenSnapshot([Peer.Owned("t8")], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var lease = await p.Attach(mux, renderer, "t8", channel: 5);
        SessionEnd loss;
        try
        {
            await StartExitDrain(p, renderer);
            p.Dispose();
            loss = await session.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
            Assert.IsFalse(session.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, loss.Message), await lease.Completion.WaitAsync(Limit));
        CheckDelivery(renderer, trailing: false, flushed: false);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task OfflineRelayTimeoutKeepsTheCatalogAndLocalAttachmentsLive(bool localAttached)
    {
        using var p = new Peer();
        const string remote = "studio/t8";
        var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned(remote)], remote: true);
        try
        {
            var output = new TestOutput();
            var sibling = localAttached ? await p.Attach(mux, output) : null;
            var retired = new TestOutput();
            var relay = await p.Attach(mux, retired, remote, channel: 5);
            await p.DropRelay(5);
            await p.ExpireDetach(relay);
            if (sibling != null)
            {
                await CheckSibling(p, sibling, output);
                await p.Detach(sibling, 4);
            }

            await p.TerminalEvent(81, "t9", "created", Peer.Owned("t9"));
            var snapshot = mux.CurrentSnapshot;
            Assert.AreEqual(ConnectionState.Connected, snapshot.Connection);
            Assert.IsNotNull(snapshot.FindPlacement(mux.SessionId("t9")));
            StringAssert.Contains(snapshot.FindMachine(new(Peer.Studio))!.OfflineGuidance!, "unreachable");
            var local = await p.Attach(mux, output);
            await p.Write(5, 0, "late"u8.ToArray());
            await CheckSibling(p, local, output);
            Assert.IsEmpty(retired.Bytes);
            Assert.AreEqual(0, retired.Flushes);
            await p.Detach(local, 4);
        }
        finally { await mux.DisposeAsync().AsTask().WaitAsync(Limit); }
    }

    [TestMethod]
    public async Task OfflineRelayTimeoutFreesBackstageButReservesTheRemoteTargetUntilClose()
    {
        using var p = new Peer();
        const string remote = "studio/t8";
        await using var mux = await p.OpenMultiplexer(
            [Peer.Owned(), AttachmentPeer.Child(remote), AttachmentPeer.Child("t9")], remote: true);
        var target = mux.SessionId(remote);
        var relay = await p.Attach(mux, address: remote, channel: 5);
        await p.DropRelay(5);
        await p.ExpireDetach(relay);

        var output = new TestOutput();
        var local = await p.Attach(mux, output, "t9");
        await p.Write(5, 0, "late"u8.ToArray());
        await CheckSibling(p, local, output);
        await p.Detach(local, 4);

        await p.PollRemote(Peer.Studio, "studio");
        Assert.AreEqual(ConnectionState.Connected, mux.CurrentSnapshot.Connection);
        Assert.IsNotNull(mux.CurrentSnapshot.FindBackstage(target));
        var denied = mux.Attach(target, new(24, 80), new TestOutput());
        Assert.AreEqual(AttachmentEndKind.Unavailable, (await denied.Completion.WaitAsync(Limit)).Kind);
        await p.Write(5, 2, []);
        await p.Fence();
        var next = await p.Attach(mux, address: remote, channel: 5);
        await p.Detach(next, 5);
    }

    [TestMethod]
    public async Task OfflineRelayTimeoutHonorsTheOriginalDeadlineWhenRouteLossCrossesDetach()
    {
        using var p = new Peer();
        const string remote = "studio/t8";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned(remote)], remote: true);
        var relay = await p.Attach(mux, address: remote, channel: 5);
        p.AdvancePoll();
        await p.Call("machine.list");
        var closing = relay.DisposeAsync();
        Assert.IsEmpty(await p.Expect(5, 2));
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        await p.ReplyMachines(Peer.Machine(state: "unreachable"));
        await p.Fence();
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        await closing.AsTask().WaitAsync(Limit);
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await relay.Completion).Kind);
        await p.Fence();

        var next = mux.Observe();
        p.Dispose(); // Loss of the actual gateway still ends the catalog.
        Assert.AreEqual(ConnectionState.Ended, (await next()).Connection);
    }

    [TestMethod]
    public async Task OfflineRelayTimeoutCannotMaskAnUnansweredLocalAttach()
    {
        using var p = new Peer();
        const string remote = "studio/t8";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned(remote)], remote: true);
        await p.Attach(mux, address: remote, channel: 5);
        var pending = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        await p.Request("terminal.attach");
        await p.DropRelay(5); // The local request expires at the poll, before the relay detaches.
        var timeout = await pending.Completion.WaitAsync(Limit);
        Assert.AreEqual(AttachmentEndKind.Disconnected, timeout.Kind);
        var next = mux.Observe();
        p.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(ConnectionState.Ended, (await next()).Connection);
        Assert.AreEqual(timeout.Message, mux.CurrentSnapshot.Status);
    }

    [TestMethod]
    public async Task EmptyRelayCloseLeavesTheGatewayOpenForALocalAttachment()
    {
        using var p = new Peer();
        const string remote = "studio/t8";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned(remote)], remote: true);
        var renderer = new TestOutput();
        var lease = await p.Attach(mux, renderer, remote);
        await p.Write(4, 2, []);
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, "Terminal stream lost; no program exit confirmed."),
            await lease.Completion.WaitAsync(Limit));
        Assert.AreEqual(0, renderer.Flushes);
        Assert.AreEqual(ConnectionState.Connected, mux.CurrentSnapshot.Connection);

        var output = new TestOutput();
        var local = await p.Attach(mux, output); // Reuse the closed channel.
        await CheckSibling(p, local, output);
        await p.Detach(local, 4);
    }

    [TestMethod]
    public async Task EmptyRelayCloseJoinsOnlyTheRemoteCardAndKeepsItsLocalRootLive()
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput();
        const string remote = "studio/t8";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), AttachmentPeer.Child(remote)], remote: true);
        var output = new TestOutput();
        var local = await p.Attach(mux, output);
        var target = mux.SessionId(remote);
        var card = await p.Attach(mux, renderer, remote, channel: 5);
        await CheckInterruptedOutput(p, card, renderer, closePayload: []);
        await CheckSibling(p, local, output);

        await p.TerminalEvent(81, "t9", "created", Peer.Owned("t9"));
        var snapshot = mux.CurrentSnapshot;
        Assert.IsNotNull(snapshot.FindPlacement(mux.SessionId("t9")));
        Assert.IsNotNull(snapshot.FindBackstage(target));
        Assert.AreEqual(MachineState.Connected, snapshot.FindMachine(snapshot.Sessions[target].ExecutionMachineId)!.State);
        await p.Detach(local, 4);
    }

    [TestMethod]
    public async Task HolderLossRevokesQueuedOutputButJoinsTheAdmittedWrite()
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput();
        await using var mux = await p.OpenMultiplexer([Peer.Owned()]);
        var lease = await p.Attach(mux, renderer, channel: 5);
        await CheckInterruptedOutput(p, lease, renderer, "{\"reason\":\"holder_lost\"}"u8.ToArray());
    }

    static async Task CheckInterruptedOutput(Peer p, ITerminalAttachment lease, BlockedOutput renderer, byte[] closePayload)
    {
        try
        {
            await QueueOutput(p, renderer);
            await p.Write(5, 2, closePayload);
            await p.Fence();
            Assert.IsTrue(lease.IsEnding);
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await lease.Completion.WaitAsync(Limit)).Kind);
        CheckDelivery(renderer, trailing: false, flushed: false);
    }

    [TestMethod, DataRow("holder_lost"), DataRow("host_shutdown"), DataRow("server_stop"),
        DataRow("stopped_by_restart"), DataRow("signaled")]
    public async Task StreamLossNeverFlushesOrReportsAnExit(string reason)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned()]);
        var output = new TestOutput();
        var lease = await p.Attach(mux, output);
        await p.Write(4, 0, [0xe2]); await p.Credit(4, 1);
        await p.Write(4, 2, JsonSerializer.SerializeToUtf8Bytes(new { reason, message = "private" }));
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, "Terminal stream lost; no program exit confirmed."),
            await lease.Completion.WaitAsync(Limit));
        Assert.IsTrue(lease.IsEnding);
        Assert.AreEqual(0, output.Flushes);
        await p.Fence();
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task DisposalJoinsTheFinalFlushEvenAfterDisconnect(bool loseGateway)
    {
        using var p = new Peer();
        var session = await p.Connect();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        using var gate = new CallbackGate();
        var output = new TestOutput(onEnd: gate.Block);
        var lease = await p.Attach(mux, output);
        Task shutdown;
        try
        {
            await p.Write(4, 2, "{\"reason\":\"killed\"}"u8.ToArray());
            await gate.Entered.WaitAsync(Limit);
            if (loseGateway)
            {
                p.Dispose();
                await session.GatewayEnded.WaitAsync(Limit);
            }
            shutdown = mux.DisposeAsync().AsTask();
            Assert.IsTrue(lease.IsEnding);
            Assert.IsFalse(lease.Completion.IsCompleted);
            Assert.IsFalse(lease.DisposeAsync().IsCompleted);
            Assert.IsFalse(shutdown.IsCompleted);
        }
        finally { gate.Release(); }
        await shutdown.WaitAsync(Limit);
        Assert.AreEqual(loseGateway ? AttachmentEndKind.Disconnected : AttachmentEndKind.Exited, (await lease.Completion).Kind);
        Assert.AreEqual(1, output.Flushes);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task GracefulShutdownJoinsAnAlreadyPendingExitDrain(bool fail)
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput(fail ? OutputFailure.SecondWrite : OutputFailure.None);
        var session = await p.OpenSnapshot([Peer.Owned("t8")], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var lease = await p.Attach(mux, renderer, "t8", channel: 5);
        Task shutdown;
        try
        {
            await StartExitDrain(p, renderer);
            shutdown = mux.DisposeAsync().AsTask();
            Assert.AreEqual(EndKind.Detached, (await session.GatewayEnded.WaitAsync(Limit)).Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
            Assert.IsFalse(shutdown.IsCompleted);
        }
        finally { renderer.Release(); }
        await shutdown.WaitAsync(Limit);
        Assert.AreEqual(fail ? RenderFailure : new AttachmentEnd(AttachmentEndKind.Exited, "Program exited."), await lease.Completion.WaitAsync(Limit));
        CheckDelivery(renderer, trailing: true, flushed: !fail);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task FailureAfterLocalDetachPreservesTheCrossingClose(bool exit)
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput(OutputFailure.FirstWrite);
        await using var mux = await p.OpenMultiplexer([Peer.Owned("t8")]);
        var lease = await p.Attach(mux, renderer, "t8", channel: 5);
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
        Assert.AreEqual(exit ? AttachmentEndKind.Exited : AttachmentEndKind.Detached, end.Kind);
        CheckDelivery(renderer, trailing: false, flushed: false);
        await p.Fence();
    }

    [TestMethod]
    public async Task CreditWindowIncludesTheBlockedFrameAndFailsClosedOnOverflow()
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput();
        var session = await p.OpenSnapshot([Peer.Owned("t8")], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var lease = await p.Attach(mux, renderer, "t8", channel: 5);
        SessionEnd loss;
        try
        {
            await p.Write(5, 0, "first"u8.ToArray());
            await renderer.Entered.WaitAsync(Limit);
            await p.Write(5, 0, new byte[(256 << 10) - 5]);
            await p.Fence(); // The entire window fits, but no bytes have been credited yet.
            await p.Write(5, 0, [65]);
            loss = await session.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, loss.Message), await lease.Completion.WaitAsync(Limit));
        CheckDelivery(renderer, trailing: false, flushed: false);
    }

    [TestMethod]
    public async Task LiveFailureDropsCreditQueuedBehindBlockedInput()
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        var lease = await p.Attach(mux, new TestOutput(bytes => {
            if (bytes.SequenceEqual("fail"u8)) throw new InvalidOperationException();
        }));
        byte[] bulk = new byte[1 << 20];
        lease.SendInput(bulk);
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
        using var renderer = new BlockedOutput();
        var session = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var sibling = await p.Attach(mux);
        var lease = await p.Attach(mux, renderer, "t8", channel: 5);
        SessionEnd loss;
        try
        {
            await StartExitDrain(p, renderer);
            _ = mux.DisposeAsync();
            Assert.IsEmpty(await p.Expect(4, 2));
            p.Dispose(); // Drop the gateway instead of acknowledging the sibling's CLOSE.
            loss = await session.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsTrue(sibling.Completion.IsCompleted);
            Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, loss.Message), await sibling.Completion);
            Assert.IsFalse(lease.Completion.IsCompleted);
            Assert.IsFalse(session.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, loss.Message), await lease.Completion.WaitAsync(Limit));
        CheckDelivery(renderer, trailing: false, flushed: false);
    }
}
