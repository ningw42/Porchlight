using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.Core.Tests;

[TestClass]
public class KillTests
{
    const string Local = Peer.Address, Remote = "studio/" + Local, RemoteId = "core-studio";
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    static async Task<CoreSession> Open(Peer p, bool docs = false)
    {
        var connecting = p.Open();
        await p.Hello(machines: true, kill: true, docs: docs); await p.ListMachines(Peer.Machine());
        await p.Reply((await p.Request("events.subscribe")).Id, new { channel = 9, seq = 80,
            terminals = new[] { Peer.Owned(Local), Peer.Owned(Remote) } });
        return await connecting.WaitAsync(Limit);
    }

    static async Task<int> ExpectKill(Peer p, string route)
    {
        var (id, args) = await p.Request("terminal.kill");
        Assert.AreEqual("terminal", args.EnumerateObject().Single().Name);
        Assert.AreEqual(route, args.GetProperty("terminal").GetString());
        return id;
    }

    static async Task Finished(Peer p, int seq, string terminal)
    {
        byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq, type = "finished", terminal } }), 10];
        await p.Write(9, 0, line); await p.Credit(9, line.Length);
    }

    [TestMethod]
    public async Task TwinsUseDistinctRoutesAndOnlyEventsRemoveThem()
    {
        using var p = new Peer(); await using var s = await Open(p);
        Assert.IsTrue(s.SupportsKill);
        await using var mux = new HerdrCoreMultiplexer(s);
        var viewer = await p.Attach(mux);
        var remote = s.KillTerminalAsync(new(RemoteId, Local));
        int remoteId = await ExpectKill(p, RemoteId + "/" + Local);
        await p.Reply(remoteId, new { address = Remote, state = "finished", reason = "killed" }); await remote.WaitAsync(Limit);
        CollectionAssert.AreEquivalent(new[] { Local, Remote }, s.Terminals.Select(t => t.Address).ToArray());
        await Finished(p, 81, Remote);
        Assert.AreEqual(Local, s.Terminals.Single().Address);

        var local = s.KillTerminalAsync(new(s.Identity.Id, Local));
        int localId = await ExpectKill(p, Local); Assert.AreNotEqual(remoteId, localId);
        await Finished(p, 82, Local); Assert.IsEmpty(s.Terminals);
        Assert.IsFalse(local.IsCompleted); // A catalog event isn't an RPC reply.
        await p.Reply(localId, new { address = Local, state = "finished", reason = "killed" }); await local.WaitAsync(Limit);
        Assert.IsFalse(viewer.Completion.IsCompleted); // Nor is the RPC ack a stream CLOSE.
        await p.Write(4, 2, "{\"reason\":\"killed\"}"u8.ToArray());
        Assert.AreEqual(AttachmentEndKind.Exited, (await viewer.Completion.WaitAsync(Limit)).Kind);
        await p.Fence(); // No implicit detach, removal, or other follow-up request.
    }

    [TestMethod]
    public async Task MissingCapabilitySendsNothing()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        Assert.IsFalse(s.SupportsKill);
        await Assert.ThrowsExactlyAsync<CoreException>(() => s.KillTerminalAsync(new(s.Identity.Id, Local)).WaitAsync(Limit));
        await p.Fence();
    }

    [TestMethod]
    public async Task OfflineOrReassignedAliasDoesNotFallBackToTheLocalTwin()
    {
        using var p = new Peer(); await using var s = await Open(p);
        async Task Reject(TerminalRef target) =>
            await Assert.ThrowsExactlyAsync<CoreException>(() => s.KillTerminalAsync(target).WaitAsync(Limit));

        await Reject(new("unknown", Local)); await Reject(new(RemoteId, "t99"));
        p.AdvancePoll(); await p.ListMachines(Peer.Machine(state: "unreachable")); await p.Fence();
        await Reject(new(RemoteId, Local));
        p.AdvancePoll(); await p.ListMachines(Peer.Machine(id: "replacement")); await p.Fence();
        Assert.AreEqual(Local, s.Terminals.Single().Address);
        await p.TerminalEvent(81, Remote, "created", Peer.Owned(Remote));
        Assert.IsTrue(s.Terminals.Any(t => t.Address == Remote)); // Same displayed address, different machine.
        await Reject(new(RemoteId, Local)); await p.Fence();
    }

    [TestMethod]
    public async Task RefusalCompletesOnlyTheKillWhileOtherRpcsInterleave()
    {
        using var p = new Peer(); await using var s = await Open(p, docs: true);
        int doc1 = await p.ReadDocument(), doc2 = await p.ReadDocument(RemoteId);
        var close = s.KillTerminalAsync(new(RemoteId, Local));
        int killId = await ExpectKill(p, RemoteId + "/" + Local);
        await using var mux = new HerdrCoreMultiplexer(s);
        var viewer = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        int attachId = (await p.Request("terminal.attach")).Id;
        Assert.AreEqual(4, new[] { doc1, doc2, killId, attachId }.Distinct().Count());
        await p.Attached(attachId); await p.Refuse(doc2); await p.Reply(doc1, new { }); await p.Fence();
        Assert.IsTrue(await viewer.Ready.WaitAsync(Limit)); Assert.IsFalse(close.IsCompleted);

        await p.Refuse(killId);
        var error = await Assert.ThrowsExactlyAsync<CoreException>(() => close.WaitAsync(Limit));
        StringAssert.Contains(error.Message, "refused terminal.kill");
        await p.Fence(); Assert.AreEqual(2, s.Terminals.Count);
        viewer.Focus(true); CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 4));
        var next = s.KillTerminalAsync(new(s.Identity.Id, Local));
        int nextId = await ExpectKill(p, Local); Assert.AreNotEqual(killId, nextId);
        await p.Reply(nextId, new { }); await next.WaitAsync(Limit);
        await p.Detach(viewer, 4);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task WrongIdOrMalformedReplyCannotAcknowledgeTheKill(bool wrongId)
    {
        using var p = new Peer(); await using var s = await Open(p);
        var close = s.KillTerminalAsync(new(s.Identity.Id, Local)); int id = await ExpectKill(p, Local);
        if (wrongId) await p.Reply(id + 2, new { }); // No such action is in flight.
        else await p.Write(0, 0, JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id,
            result = new { }, error = new { code = -32000, message = "ambiguous" } }));
        await Assert.ThrowsExactlyAsync<CoreException>(() => close.WaitAsync(Limit));
        Assert.AreEqual(EndKind.Disconnected, (await s.Completion.WaitAsync(Limit)).Kind);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task PendingKillFailsOnLossOrSessionClose(bool closeSession)
    {
        using var p = new Peer(); await using var s = await Open(p);
        var close = s.KillTerminalAsync(new(s.Identity.Id, Local)); await ExpectKill(p, Local);
        if (closeSession) await s.DisposeAsync().AsTask().WaitAsync(Limit); else p.Dispose();
        await Assert.ThrowsExactlyAsync<CoreException>(() => close.WaitAsync(Limit));
        Assert.AreEqual(closeSession ? EndKind.Detached : EndKind.Disconnected, (await s.Completion.WaitAsync(Limit)).Kind);
        await Assert.ThrowsExactlyAsync<CoreException>(() => s.KillTerminalAsync(new(s.Identity.Id, Local)).WaitAsync(Limit));
    }

    [TestMethod]
    public async Task UnansweredKillHoldsTheSingleSlotUntilALateAcceptance()
    {
        using var p = new Peer(timeoutSeconds: 25); await using var s = await Open(p);
        var close = s.KillTerminalAsync(new(RemoteId, Local)); int id = await ExpectKill(p, RemoteId + "/" + Local);
        async Task NoOverlap() =>
            await Assert.ThrowsExactlyAsync<CoreException>(() => s.KillTerminalAsync(new(s.Identity.Id, Local)).WaitAsync(Limit));
        await NoOverlap(); await p.Fence();
        // Past the app's 10-second feedback deadline: Core has no deadline of its own and never retries.
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => close.WaitAsync(TimeSpan.FromSeconds(11)));
        await NoOverlap(); await p.Fence();
        await p.Reply(id, new { }); await close.WaitAsync(Limit); // A late acceptance is still an acceptance.
        await p.Fence(); Assert.AreEqual(2, s.Terminals.Count);
        var next = s.KillTerminalAsync(new(s.Identity.Id, Local)); int nextId = await ExpectKill(p, Local);
        Assert.AreNotEqual(id, nextId); await p.Reply(nextId, new { }); await next.WaitAsync(Limit);
    }
}
