using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class AttachmentTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task VisitedRootsAndOneChildStreamIndependentlyAndCloseTogether()
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        var child = new { address = "t6", state = "live", parent = Peer.Address };
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8"), Peer.Owned(remote), child], docs: false, remote: true);
        var local = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => { });
        int received = 0;
        var background = s.Attach(new(Peer.Studio, Peer.Address), 30, 90, chars => received += chars.Length);
        var other = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { });
        var card = s.Attach(new(s.Identity.Id, "t6"), 24, 80, _ => { }, AttachmentRole.Auxiliary);
        var first = await p.Request("terminal.attach");
        var second = await p.Request("terminal.attach");
        Assert.AreEqual(Peer.Studio + "/t74", second.Args.GetProperty("terminal").GetString());
        var third = await p.Request("terminal.attach");
        var fourth = await p.Request("terminal.attach");
        Assert.ThrowsExactly<CoreException>(() => s.Attach(new(Peer.Studio, Peer.Address), 24, 80, _ => { }));
        await p.Attached(third.Id, 6, "t8", auto: false);
        await p.Attached(fourth.Id, 7, "t6");
        await p.Attached(second.Id, 5, remote);
        await p.Attached(first.Id);
        foreach (var lease in new[] { local, background, other, card }) Assert.IsTrue(await lease.Accepted.WaitAsync(Limit));

        byte[] block = new byte[16 * 1024];
        for (int i = 0; i < 33; ++i)
        {
            await p.Write(5, 0, block); await p.Credit(5, block.Length);
            if (i == 16)
            {
                await p.Write(4, 0, "ok"u8.ToArray()); await p.Credit(4, 2);
                await p.Fence();
            }
        }
        Assert.AreEqual(33 * block.Length, received);
        background.Input("r"u8, synchronousReply: true); other.Input("u"u8);
        local.Focus(true); card.Resize(20, 70);
        CollectionAssert.AreEqual("r"u8.ToArray(), await p.Expect(5, 6));
        CollectionAssert.AreEqual("u"u8.ToArray(), await p.Expect(6, 0));
        CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 4));
        CollectionAssert.AreEqual(new byte[] { 70, 0, 20, 0 }, await p.Expect(7, 3));

        var shutdown = s.DisposeAsync().AsTask();
        for (uint ch = 4; ch <= 7; ++ch) Assert.IsEmpty(await p.Expect(ch, 2));
        for (uint ch = 7; ch >= 4; --ch) await p.Write(ch, 2, []);
        await shutdown.WaitAsync(Limit);
    }

    [TestMethod, DataRow("exited"), DataRow("killed")]
    public async Task BlockedBackgroundRendererDoesNotDelayGrantsSiblingCreditOrCatalogEvents(string reason)
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        var hidden = await p.Attach(s, renderer.Render);
        TerminalAttachment sibling;
        try
        {
            await p.Write(4, 0, "first"u8.ToArray()); await renderer.Entered.WaitAsync(Limit);
            sibling = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { });
            await p.Write(4, 0, [.. "second"u8, 0xe2]); // An incomplete scalar must flush after the trailing DATA.
            await p.Attached((await p.Request("terminal.attach")).Id, 5, "t8");
            Assert.IsTrue(await sibling.Accepted.WaitAsync(TimeSpan.FromSeconds(2)));
            await p.Write(5, 0, [65]); await p.Credit(5, 1);
            await p.TerminalEvent(81, "t10", "created", Peer.Owned("t10"));
            Assert.IsTrue(s.Terminals.Any(t => t.Address == "t10"));
            await p.Write(4, 2, JsonSerializer.SerializeToUtf8Bytes(new { reason }));
            await p.Fence();
            Assert.IsFalse(hidden.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(EndKind.Exited, (await hidden.Completion.WaitAsync(Limit)).Kind);
        Assert.AreEqual("firstsecond\uFFFD", renderer.Text);
        await p.Detach(sibling, 5);
    }

    [TestMethod, DataRow("exited", true), DataRow("killed", false)]
    public async Task GatewayLossDuringExitDrainCannotReportATruncatedExit(string reason, bool queuedData)
    {
        using var p = new Peer();
        using var renderer = new BlockedRenderer();
        await using var s = await p.Connect();
        var lease = await p.Attach(s, renderer.Render);
        SessionEnd loss;
        try
        {
            await p.Write(4, 0, [.. "first"u8, 0xe2]);
            await renderer.Entered.WaitAsync(Limit);
            if (queuedData) await p.Write(4, 0, "queued"u8.ToArray());
            await p.Write(4, 2, JsonSerializer.SerializeToUtf8Bytes(new { reason }));
            await p.Fence(); // CLOSE was processed, but even the decoder flush is still queued.
            p.Dispose();
            loss = await s.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(loss, await lease.Completion.WaitAsync(Limit));
        Assert.AreEqual("first", renderer.Text);
    }

    [TestMethod]
    public async Task TwoViewsOfLocalAndRemoteTwinsKeepIndependentStreamsOnOnePipe()
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned(remote)], docs: false, remote: true);
        var localText = new StringBuilder(); var remoteText = new StringBuilder();
        var workspace = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, c => localText.Append(c));
        var auxiliary = s.Attach(new(Peer.Studio, Peer.Address), 20, 60, c => remoteText.Append(c), AttachmentRole.Auxiliary);
        var (a, localArgs) = await p.Request("terminal.attach");
        var (b, remoteArgs) = await p.Request("terminal.attach");
        Assert.AreEqual(Peer.Address, localArgs.GetProperty("terminal").GetString());
        Assert.AreEqual(Peer.Studio + "/t74", remoteArgs.GetProperty("terminal").GetString());
        Assert.ThrowsExactly<CoreException>(() => s.Attach(new(Peer.Studio, Peer.Address), 10, 20, _ => { }, AttachmentRole.Auxiliary));
        workspace.Input("a"u8, synchronousReply: true);
        auxiliary.Input("b"u8, synchronousReply: true);
        await p.Attached(b, 7, remote, auto: false);
        CollectionAssert.AreEqual("b"u8.ToArray(), await p.Expect(7, 0));
        await p.Attached(a);
        CollectionAssert.AreEqual("a"u8.ToArray(), await p.Expect(4, 6));
        workspace.Resize(20, 90); auxiliary.Focus(true); auxiliary.Resize(30, 100);
        CollectionAssert.AreEqual(new byte[] { 90, 0, 20, 0 }, await p.Expect(4, 3));
        CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(7, 4));
        CollectionAssert.AreEqual(new byte[] { 100, 0, 30, 0 }, await p.Expect(7, 3));
        await p.Write(4, 0, [0xe2]); await p.Credit(4, 1);
        await p.Write(7, 0, "remote"u8.ToArray()); await p.Credit(7, 6);
        await p.Detach(auxiliary, 7); LateCallbacks(auxiliary);
        await p.Write(4, 0, [0x82, 0xac]); await p.Credit(4, 2);
        Assert.AreEqual("€", localText.ToString()); Assert.AreEqual("remote", remoteText.ToString());
        await p.Detach(workspace, 4);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ShutdownClosesBothChannelsWithoutWaitingForTheFirstAck(bool granted)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        var workspace = await p.Attach(s, _ => { });
        var auxiliary = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { }, AttachmentRole.Auxiliary);
        int id = (await p.Request("terminal.attach")).Id;
        if (granted) { await p.Attached(id, 7, "t8"); Assert.IsTrue(await auxiliary.Accepted); }
        var shutdown = s.DisposeAsync().AsTask();
        Assert.IsEmpty(await p.Expect(4, 2));
        if (!granted) await p.Attached(id, 7, "t8"); // crosses the workspace CLOSE
        Assert.IsEmpty(await p.Expect(7, 2));
        await p.Write(7, 2, []);
        Assert.IsTrue((await auxiliary.Completion.WaitAsync(Limit)).IsLocalDetach);
        Assert.IsFalse(workspace.Completion.IsCompleted);
        await p.Write(4, 2, []); await shutdown.WaitAsync(Limit);
        Assert.IsTrue((await workspace.Completion).IsLocalDetach);
        await p.ExpectEnd();
    }

    [TestMethod, DataRow(true, AttachmentRole.Workspace), DataRow(false, AttachmentRole.Workspace),
        DataRow(true, AttachmentRole.Auxiliary), DataRow(false, AttachmentRole.Auxiliary)]
    public async Task LateGrantOrAckAfterTimeoutCannotDisturbTheOtherChannel(bool granted, AttachmentRole role)
    {
        var clock = new FakeTimeProvider();
        using var p = new Peer();
        var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false, time: clock);
        var text = new StringBuilder();
        var expiring = s.Attach(new(s.Identity.Id, "t8"), 24, 80, c => text.Append(c), role);
        int id = (await p.Request("terminal.attach")).Id;
        var workspace = await p.Attach(s, _ => { }); // granting this cannot disarm the other timer
        if (granted)
        {
            await p.Attached(id, 7, "t8"); Assert.IsTrue(await expiring.Accepted);
            _ = expiring.DisposeAsync(); Assert.IsEmpty(await p.Expect(7, 2));
        }
        else expiring.Input("discard"u8);
        clock.Advance(TimeSpan.FromSeconds(granted ? 2 : 10));
        Assert.AreEqual(EndKind.Disconnected, (await expiring.Completion.WaitAsync(Limit)).Kind);
        Assert.AreEqual(granted, await expiring.Accepted);
        Assert.ThrowsExactly<CoreException>(() => s.Attach(new(s.Identity.Id, "t8"), 30, 90, _ => { }, role));
        workspace.Input("live"u8); CollectionAssert.AreEqual("live"u8.ToArray(), await p.Expect(4, 0));
        if (!granted) { await p.Attached(id, 7, "t8"); Assert.IsEmpty(await p.Expect(7, 2)); }
        await p.Write(7, 0, "late"u8.ToArray()); await p.Write(7, 2, []); await p.Fence();
        Assert.AreEqual("", text.ToString());
        var next = s.Attach(new(s.Identity.Id, "t8"), 30, 90, _ => { }, role);
        await p.Attached((await p.Request("terminal.attach")).Id, 7, "t8"); Assert.IsTrue(await next.Accepted);
        await p.Detach(next, 7); await p.Detach(workspace, 4); await s.DisposeAsync();
    }

    [TestMethod, DataRow("close"), DataRow("shutdown"), DataRow("disconnect")]
    public async Task BlockedRendererKeepsItsDetachTimeoutAcrossLaterEnds(string next)
    {
        var clock = new FakeTimeProvider();
        using var renderer = new BlockedRenderer();
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false, time: clock);
        var expiring = await p.Attach(s, renderer.Render);
        var sibling = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { });
        try
        {
            await p.Attached((await p.Request("terminal.attach")).Id, 5, "t8");
            Assert.IsTrue(await sibling.Accepted.WaitAsync(Limit));
            await p.Write(4, 0, "paint"u8.ToArray());
            await renderer.Entered.WaitAsync(Limit);
            _ = expiring.DisposeAsync();
            Assert.IsEmpty(await p.Expect(4, 2));
            clock.Advance(TimeSpan.FromSeconds(2)); // The sibling keeps the pipe alive after timeout.
            if (next == "close")
            {
                await p.Write(4, 2, []);
                await p.Fence();
            }
            else if (next == "shutdown")
            {
                _ = s.DisposeAsync();
                Assert.IsEmpty(await p.Expect(5, 2));
                await p.Write(5, 2, []);
                Assert.AreEqual(EndKind.Detached, (await s.GatewayEnded.WaitAsync(Limit)).Kind);
            }
            else
            {
                p.Dispose();
                Assert.AreEqual(EndKind.Disconnected, (await s.GatewayEnded.WaitAsync(Limit)).Kind);
            }
            Assert.IsFalse(expiring.Completion.IsCompleted);
            renderer.Release();
            var result = await expiring.Completion.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, result.Kind);
            StringAssert.Contains(result.Message, "Detach was not confirmed");
        }
        finally { renderer.Release(); p.Dispose(); }
    }

    [TestMethod]
    public async Task SolePendingGrantAfterDropClosesOnlyItsChannel()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t74")], docs: false, remote: true);
        p.AdvancePoll(); await p.Call("machine.list");
        var lease = s.Attach(new(Peer.Studio, Peer.Address), 24, 80, _ => { });
        int id = (await p.Request("terminal.attach")).Id;
        lease.Input([1]);
        await p.Reply(4, new { machines = new[] { new { id = Peer.Studio, name = "studio", state = "unreachable" } } });
        await p.Attached(id, address: "studio/t74");
        Assert.IsFalse(await lease.Accepted.WaitAsync(Limit));
        Assert.IsEmpty(await p.Expect(4, 2)); await p.Write(4, 2, []);
        Assert.IsTrue((await lease.Completion.WaitAsync(Limit)).IsLocalDetach);
        await p.PollRemote(Peer.Studio, "studio");
        Assert.AreEqual("studio/t74", s.Terminals.Single().Address);
    }

    [TestMethod, DataRow("studio/t74"), DataRow("office/t74")]
    public async Task GrantDuringRenameAcceptsRequestOrCurrentAlias(string granted)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t74")], docs: false, remote: true);
        p.AdvancePoll(); await p.Call("machine.list");
        var lease = s.Attach(new(Peer.Studio, Peer.Address), 24, 80, _ => { });
        var (id, args) = await p.Request("terminal.attach");
        Assert.AreEqual(Peer.Studio + "/t74", args.GetProperty("terminal").GetString());
        await p.Reply(4, new { machines = new[] { new { id = Peer.Studio, name = "office", state = "connected" } } });
        await p.Attached(id, address: granted);
        Assert.IsTrue(await lease.Accepted.WaitAsync(Limit)); await p.Fence();
        Assert.AreEqual("office/t74", s.Terminals.Single().Address);
        await p.Detach(lease, 4);
    }

    public enum Loss { Offline, Reassigned, Unplaced }

    [TestMethod, DataRow(Loss.Offline, AttachmentRole.Workspace), DataRow(Loss.Reassigned, AttachmentRole.Workspace),
        DataRow(Loss.Unplaced, AttachmentRole.Workspace), DataRow(Loss.Offline, AttachmentRole.Auxiliary), DataRow(Loss.Unplaced, AttachmentRole.Auxiliary)]
    public async Task LosingOwnershipOrExecutionRouteClosesOnlyTheAffectedLease(Loss loss, AttachmentRole role)
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned(remote)], docs: false, remote: true);
        var workspace = await p.Attach(s, _ => { });
        var cached = s.Attach(new(Peer.Studio, Peer.Address), 24, 80, _ => { }, role);
        await p.Attached((await p.Request("terminal.attach")).Id, 7, remote); Assert.IsTrue(await cached.Accepted);
        if (loss != Loss.Unplaced)
        {
            p.AdvancePoll();
            await p.Reply((await p.Request("machine.list")).Id, new {
                machines = new[] { new { id = loss == Loss.Offline ? Peer.Studio : "replacement", name = "studio",
                    state = loss == Loss.Offline ? "unreachable" : "connected" } }
            });
            await p.Write(4, 0, "live"u8.ToArray());
            Assert.IsEmpty(await p.Expect(7, 2)); await p.Credit(4, 4);
        }
        else
        {
            int bytes = await p.WriteTerminalEvent(81, remote, "labels", new { labels = new { } });
            Assert.IsEmpty(await p.Expect(7, 2)); await p.Credit(9, bytes);
        }
        await p.Write(7, 2, []); Assert.IsTrue((await cached.Completion.WaitAsync(Limit)).IsLocalDetach);
        workspace.Input("live"u8); CollectionAssert.AreEqual("live"u8.ToArray(), await p.Expect(4, 0));
        await p.Detach(workspace, 4);
    }

    [TestMethod]
    public async Task SessionShutdownEndsAtTheLastGrantedDeadlineEvenWithAPendingRequest()
    {
        var clock = new FakeTimeProvider();
        using var p = new Peer();
        var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false, time: clock);
        var workspace = await p.Attach(s, _ => { });
        var pending = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { }, AttachmentRole.Auxiliary);
        await p.Request("terminal.attach");
        _ = workspace.DisposeAsync(); Assert.IsEmpty(await p.Expect(4, 2));
        clock.Advance(TimeSpan.FromSeconds(1));
        var shutdown = s.DisposeAsync();
        clock.Advance(TimeSpan.FromSeconds(1)); // The pending RPC must not prolong shutdown.
        await shutdown.AsTask().WaitAsync(Limit);
        Assert.IsFalse(await pending.Accepted);
        Assert.AreEqual(EndKind.Detached, (await workspace.Completion).Kind);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true)]
    public async Task LateGrantAfterRouteLossIsClosedWithoutDisturbingWorkspace(bool timeout, bool renamedOffline)
    {
        var clock = new FakeTimeProvider();
        using var p = new Peer();
        const string remote = "studio/t74";
        var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned(remote)], docs: false, remote: true, time: clock);
        var workspace = await p.Attach(s, _ => { });
        var auxiliary = s.Attach(new(Peer.Studio, Peer.Address), 24, 80, _ => { }, AttachmentRole.Auxiliary);
        int id = (await p.Request("terminal.attach")).Id;
        auxiliary.Input("discard"u8);
        if (timeout) p.AdvancePoll();
        else await p.TerminalEvent(81, remote, "removed", null);
        object[] machines = renamedOffline ? [new { id = Peer.Studio, name = "office", state = "unreachable" }] : [];
        await p.Reply((await p.Request("machine.list")).Id, new { machines });
        await p.Attached(id, 7, renamedOffline ? "office/t74" : remote);
        Assert.IsEmpty(await p.Expect(7, 2)); await p.Write(7, 2, []);
        Assert.IsFalse(await auxiliary.Accepted.WaitAsync(Limit));
        await p.Write(4, 0, "live"u8.ToArray()); await p.Credit(4, 4);
        await p.Detach(workspace, 4); await s.DisposeAsync();
    }

    [TestMethod]
    public async Task FullPreGrantQueueRetiresOnlyTheBackedUpViewer()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        var workspace = await p.Attach(s, _ => { });
        var auxiliary = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { }, AttachmentRole.Auxiliary);
        int id = (await p.Request("terminal.attach")).Id;
        for (int i = 0; i < 1025; i++) auxiliary.Input("x"u8);
        Assert.AreEqual(EndKind.Disconnected, (await auxiliary.Completion.WaitAsync(Limit)).Kind);
        workspace.Input("live"u8); CollectionAssert.AreEqual("live"u8.ToArray(), await p.Expect(4, 0));
        await p.Attached(id, 7, "t8"); Assert.IsEmpty(await p.Expect(7, 2)); await p.Write(7, 2, []);
        await p.Detach(workspace, 4);
    }

    [TestMethod]
    public async Task LastHealthyDetachRetiresPipeWithAnUnansweredTimedOutRequest()
    {
        var clock = new FakeTimeProvider();
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false, time: clock);
        var workspace = await p.Attach(s, _ => { });
        var auxiliary = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { }, AttachmentRole.Auxiliary);
        await p.Request("terminal.attach");
        clock.Advance(TimeSpan.FromSeconds(10));
        var timeout = await auxiliary.Completion.WaitAsync(Limit);
        Assert.AreEqual(EndKind.Disconnected, timeout.Kind);
        await p.Fence(); // The healthy workspace still needs the pipe.
        await p.Detach(workspace, 4);
        Assert.AreEqual(timeout, await s.Completion.WaitAsync(Limit));
        await p.ExpectEnd();
    }

    [TestMethod]
    public async Task LateGrantAfterAttachTimeoutGetsItsOwnCloseDeadline()
    {
        var clock = new FakeTimeProvider();
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false, time: clock);
        var workspace = await p.Attach(s, _ => { });
        var auxiliary = s.Attach(new(s.Identity.Id, "t8"), 24, 80, _ => { }, AttachmentRole.Auxiliary);
        int id = (await p.Request("terminal.attach")).Id;
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.IsFalse(await auxiliary.Accepted.WaitAsync(Limit));
        await p.Attached(id, 7, "t8"); Assert.IsEmpty(await p.Expect(7, 2));
        await p.Detach(workspace, 4);
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        await p.Fence(); // A late acknowledgment could still free the auxiliary slot.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var end = await s.Completion.WaitAsync(Limit);
        Assert.AreEqual(EndKind.Disconnected, end.Kind);
        StringAssert.Contains(end.Message, "Detach was not confirmed");
        await p.ExpectEnd();
    }

    static void LateCallbacks(TerminalAttachment old)
    {
        old.Input("old key"u8); old.Input("old reply"u8, synchronousReply: true);
        old.Resize(10, 19); old.Focus(false);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task DetachOrExitThenAttachAnotherTerminalOnTheSamePipe(bool exit)
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var aText = new StringBuilder(); var bText = new StringBuilder();
        var a = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, chars => aText.Append(chars));
        int aId = (await p.Request("terminal.attach")).Id;
        await p.Attached(aId, auto: !exit); Assert.IsTrue(await a.Accepted.WaitAsync(Limit));
        a.Input("a"u8, synchronousReply: true);
        CollectionAssert.AreEqual("a"u8.ToArray(), await p.Expect(4, exit ? (byte)0 : (byte)6));
        await p.Write(4, 0, [(byte)'A', 0xe2]); await p.Credit(4, 2); // unfinished UTF-8 scalar belongs to A

        await p.TerminalEvent(81, "t8", "created", Peer.Owned("t8"));
        if (exit)
        {
            await p.Write(4, 2, "{\"reason\":\"exited\",\"exit_code\":0}"u8.ToArray());
            Assert.AreEqual(EndKind.Exited, (await a.Completion.WaitAsync(Limit)).Kind);
        }
        else await p.Detach(a, 4);
        Assert.IsFalse(s.Completion.IsCompleted);
        string frozen = aText.ToString(); StringAssert.StartsWith(frozen, "A");

        var b = s.Attach(new(s.Identity.Id, "t8"), 32, 100, chars => bText.Append(chars));
        var (bId, args) = await p.Request("terminal.attach");
        Assert.AreNotEqual(aId, bId); Assert.AreEqual("t8", args.GetProperty("terminal").GetString());
        LateCallbacks(a); b.Input("b"u8, synchronousReply: true); // queue only B; use B's negotiated gate
        uint bChannel = exit ? 7u : 4u; // a confirmed close permits reusing the numeric channel
        await p.Attached(bId, bChannel, "t8", auto: exit); Assert.IsTrue(await b.Accepted.WaitAsync(Limit));
        CollectionAssert.AreEqual("b"u8.ToArray(), await p.Expect(bChannel, exit ? (byte)6 : (byte)0));
        await a.DisposeAsync(); LateCallbacks(a); // old viewer finally shuts down while B is active
        await p.Write(bChannel, 0, "B"u8.ToArray()); await p.Credit(bChannel, 1);
        Assert.AreEqual("B", bText.ToString()); Assert.AreEqual(frozen, aText.ToString());
        await p.Detach(b, bChannel); await p.Fence();
    }

    [TestMethod]
    public async Task DisposedBeforeReplySendsOnlyCloseAndHoldsSlotUntilAck()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var a = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {});
        int id = (await p.Request("terminal.attach")).Id;
        LateCallbacks(a); var closing = a.DisposeAsync(); LateCallbacks(a);
        void NoOverlap() => Assert.ThrowsExactly<CoreException>(() => s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {}));
        NoOverlap(); await p.Fence(); // before the reply the client doesn't even know the channel
        await p.Attached(id); Assert.IsTrue(await a.Accepted.WaitAsync(Limit));
        Assert.IsEmpty(await p.Expect(4, 2)); Assert.IsFalse(a.Completion.IsCompleted);
        NoOverlap(); LateCallbacks(a); await p.Write(4, 2, []);
        await closing.AsTask().WaitAsync(Limit); Assert.AreEqual(EndKind.Detached, (await a.Completion).Kind);
        var b = await p.Attach(s, _ => {}); await p.Detach(b, 4);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task OrdinaryRefusalDiscardsOnlyThatLeasesInput(bool disposed)
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var a = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {});
        int id = (await p.Request("terminal.attach")).Id; LateCallbacks(a);
        var close = disposed ? a.DisposeAsync().AsTask() : Task.CompletedTask;
        await p.Refuse(id); Assert.IsFalse(await a.Accepted.WaitAsync(Limit));
        Assert.AreNotEqual(EndKind.Exited, (await a.Completion.WaitAsync(Limit)).Kind);
        await close.WaitAsync(Limit); await p.Fence();

        var b = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {});
        int next = (await p.Request("terminal.attach")).Id; Assert.AreNotEqual(id, next);
        LateCallbacks(a); b.Focus(true); await p.Attached(next, 7);
        Assert.IsTrue(await b.Accepted.WaitAsync(Limit));
        CollectionAssert.AreEqual(new byte[]{1}, await p.Expect(7, 4));
        await p.Detach(b, 7);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task MissingReplyOrDetachAckRetiresUncertainPipe(bool accepted)
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var lease = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {});
        int id = (await p.Request("terminal.attach")).Id;
        if (accepted) { await p.Attached(id); Assert.IsTrue(await lease.Accepted.WaitAsync(Limit)); }
        var closing = lease.DisposeAsync();
        if (accepted) Assert.IsEmpty(await p.Expect(4, 2));
        // The peer never answers. Without a trusted close boundary, do not reuse the pipe.
        p.Clock.Advance(TimeSpan.FromSeconds(2));
        await closing.AsTask().WaitAsync(Limit);
        Assert.AreEqual(accepted, await lease.Accepted);
        Assert.AreNotEqual(EndKind.Exited, (await lease.Completion).Kind);
        Assert.AreNotEqual(EndKind.Exited, (await s.Completion.WaitAsync(Limit)).Kind);
        Assert.ThrowsExactly<CoreException>(() => s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {}));
    }

    [TestMethod]
    public async Task ClosingDuringRenderWaitsForCallbackAndDropsItsLateReplyAndCredit()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        TerminalAttachment? a = null;
        bool returned = false;
        a = await p.Attach(s, _ => {
            entered.SetResult(); if (!release.Wait(Limit)) throw new TimeoutException();
            LateCallbacks(a!); returned = true;
        });
        await p.Write(4, 0, "paint"u8.ToArray()); await entered.Task.WaitAsync(Limit);
        var closing = a.DisposeAsync();
        try
        {
            Assert.IsEmpty(await p.Expect(4, 2)); await p.Write(4, 2, []);
            Assert.IsFalse(a.Completion.IsCompleted);
            Assert.ThrowsExactly<CoreException>(() => s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {}));
        }
        finally { release.Set(); }
        await closing.AsTask().WaitAsync(Limit);
        Assert.AreEqual(EndKind.Detached, (await a.Completion).Kind); Assert.IsTrue(returned);
        await p.Fence(); // no render reply, input, or credit on the closed channel
    }

    [TestMethod]
    public async Task BackedUpInputNeverCrossesTheNextAttachRequest()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var a = await p.Attach(s, _ => {});
        byte[] bulk = new byte[1 << 20], old = "queued for A"u8.ToArray();
        a.Input(bulk); // Stop reading mid-frame while the client has a backlog for A.
        Assert.AreEqual((4u, (byte)0, bulk.Length), await p.ReadHeader());
        for (int i = 0; i < 16; i++) a.Input(old);
        await p.Write(4, 2, "{\"reason\":\"exited\"}"u8.ToArray());
        async Task<TerminalAttachment> NextViewer()
        {
            Assert.AreEqual(EndKind.Exited, (await a.Completion.WaitAsync(Limit)).Kind);
            return s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {});
        }
        var next = NextViewer(); await p.ReadPayload(bulk.Length);
        int id;
        for (int count = 0;; count++)
        {
            var frame = await p.ReadHeader(); var payload = await p.ReadPayload(frame.Length);
            Assert.AreEqual((byte)0, frame.Kind);
            if (frame.Channel == 0)
            {
                using var request = JsonDocument.Parse(payload);
                Assert.AreEqual("terminal.attach", request.RootElement.GetProperty("method").GetString());
                id = request.RootElement.GetProperty("id").GetInt32(); break;
            }
            // Already written frames can still be in transit, but only before the new attach.
            Assert.IsTrue(count < 16); Assert.AreEqual(4u, frame.Channel); CollectionAssert.AreEqual(old, payload);
        }
        var b = await next; await p.Attached(id, 4); Assert.IsTrue(await b.Accepted.WaitAsync(Limit));
        b.Input("B"u8); CollectionAssert.AreEqual("B"u8.ToArray(), await p.Expect(4, 0));
        await p.Detach(b, 4);
    }

    [TestMethod]
    public async Task EmptyCloseCannotAcknowledgeACloseStillQueuedBehindInput()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var a = await p.Attach(s, _ => {});
        byte[] bulk = new byte[1 << 20]; a.Input(bulk);
        Assert.AreEqual((4u, (byte)0, bulk.Length), await p.ReadHeader()); // leave the writer blocked in A's payload
        var closing = a.DisposeAsync();
        await p.Write(4, 2, []); // the peer has not received a CLOSE and has no process exit reason
        await closing.AsTask().WaitAsync(Limit);
        Assert.AreEqual(EndKind.Disconnected, (await a.Completion).Kind);
        Assert.AreEqual(EndKind.Disconnected, (await s.Completion.WaitAsync(Limit)).Kind);
    }

    [TestMethod]
    public async Task DataOnRetiredChannelFailsClosedWithoutDeliveringToNewViewer()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        var a = await p.Attach(s, _ => {}); await p.Detach(a, 4);
        var rendered = new StringBuilder();
        var b = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, chars => rendered.Append(chars));
        await p.Attached((await p.Request("terminal.attach")).Id, 7); Assert.IsTrue(await b.Accepted.WaitAsync(Limit));
        await p.Write(4, 0, "stale frame"u8.ToArray());
        Assert.AreEqual(EndKind.Disconnected, (await b.Completion.WaitAsync(Limit)).Kind);
        Assert.AreEqual(EndKind.Disconnected, (await s.Completion.WaitAsync(Limit)).Kind);
        Assert.AreEqual("", rendered.ToString()); Assert.AreEqual(EndKind.Detached, (await a.Completion).Kind);
    }
}
