using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.Core.Tests;

[TestClass]
public class KillTests
{
    const string Local = Peer.Address, Remote = "studio/" + Local, RemoteId = Peer.Studio;
    const string Unavailable = "That program or machine is no longer available. Select a live terminal on the intended machine.";
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    static async Task<IMultiplexer> Open(Peer p, bool docs = false)
    {
        var connecting = p.Open();
        await p.Hello(machines: true, kill: true, docs: docs, run: true);
        await p.ListMachines(Peer.Machine());
        await p.Reply((await p.Request("events.subscribe")).Id, new { channel = 9, seq = 80,
            terminals = new[] { Peer.Owned(Local), Peer.Owned(Remote) } });
        return new HerdrCoreMultiplexer(await connecting.WaitAsync(Limit));
    }

    static TabId Tab(IMultiplexer mux, string address) => mux.CurrentSnapshot.FindPlacement(mux.SessionId(address))!.Tab.Id;

    static async Task<int> ExpectKill(Peer p, string route)
    {
        var (id, args) = await p.Request("terminal.kill");
        Assert.AreEqual("terminal", args.EnumerateObject().Single().Name);
        Assert.AreEqual(route, args.GetProperty("terminal").GetString());
        return id;
    }

    [TestMethod]
    public async Task ConnectingDoesNotDispatchOrChangeStartupAndDefaultThrowsSynchronously()
    {
        using var p = new Peer();
        await using IMultiplexer mux = HerdrCoreMultiplexer.Open(new(Pipe: p.PipePath),
            new LaunchIo(_ => null, _ => null, (_, _, ct) => p.OpenStreamAsync(ct)!,
                (_, _, _) => throw new InvalidOperationException()), p.Clock);
        await p.ReadHelloRequestAsync();
        var initial = mux.CurrentSnapshot;
        Assert.AreEqual(ConnectionState.Connecting, initial.Connection);
        Assert.ThrowsExactly<ArgumentException>(() => { _ = mux.CloseTabAsync(default); });
        var close = mux.CloseTabAsync(new("unknown"));
        Assert.IsTrue(close.IsCompletedSuccessfully);
        Assert.AreEqual(new CloseResult.Disconnected(), await close);
        Assert.AreSame(initial, mux.CurrentSnapshot);
    }

    [TestMethod]
    public async Task TwinsUseDistinctRoutesAndOnlyEventsRemoveThem()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        Assert.IsTrue(mux.CurrentSnapshot.Capabilities.CanCloseTab);
        var viewer = await p.Attach(mux);
        var localTab = Tab(mux, Local);
        var remoteTab = Tab(mux, Remote);
        var remote = mux.CloseTabAsync(remoteTab);
        int remoteId = await ExpectKill(p, RemoteId + "/" + Local);
        await p.Reply(remoteId, new { address = Remote, state = "finished", reason = "killed" });
        Assert.AreEqual(new CloseResult.Accepted(), await remote.WaitAsync(Limit));
        Assert.IsNotNull(mux.CurrentSnapshot.FindTab(remoteTab));
        await p.TerminalEvent(81, Remote, "finished", null);
        Assert.IsNull(mux.CurrentSnapshot.FindTab(remoteTab));
        Assert.IsNotNull(mux.CurrentSnapshot.FindTab(localTab));
        Assert.IsFalse(viewer.IsEnding);

        var local = mux.CloseTabAsync(localTab);
        int localId = await ExpectKill(p, Local);
        Assert.AreNotEqual(remoteId, localId);
        await p.TerminalEvent(82, Local, "finished", null);
        Assert.IsEmpty(mux.CurrentSnapshot.Sessions);
        Assert.IsFalse(local.IsCompleted); // A catalog event isn't an RPC reply.
        await p.Reply(localId, new { address = Local, state = "finished", reason = "killed" });
        Assert.AreEqual(new CloseResult.Accepted(), await local.WaitAsync(Limit));
        Assert.IsFalse(viewer.Completion.IsCompleted); // Nor is the RPC ack a stream CLOSE.
        await p.Write(4, 2, "{\"reason\":\"killed\"}"u8.ToArray());
        Assert.AreEqual(AttachmentEndKind.Exited, (await viewer.Completion.WaitAsync(Limit)).Kind);
        await p.Fence();
    }

    [TestMethod]
    public async Task MissingCapabilityRejectsEvenUnrecognizedTokensWithoutSending()
    {
        using var p = new Peer(); await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        Assert.IsFalse(mux.CurrentSnapshot.Capabilities.CanCloseTab);
        var unsupported = new CloseResult.Failed("This core does not support terminal.kill.");
        Assert.AreEqual(unsupported, await mux.CloseTabAsync(Tab(mux, Local)));
        Assert.AreEqual(unsupported, await mux.CloseTabAsync(new("unknown")));
        await p.Fence();
    }

    [TestMethod]
    public async Task UnknownTabsAndOfflineOrReassignedAliasesNeverFallBackToTheLocalTwin()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var remote = Tab(mux, Remote);
        async Task Reject(TabId tab) =>
            Assert.AreEqual(new CloseResult.Failed(Unavailable), await mux.CloseTabAsync(tab).WaitAsync(Limit));

        foreach (var token in new[] { "unknown", "session/peer/t74", "tab//t74", "tab/peer/t0", "tab/peer/t74/x",
                                      "tab/unknown/t74", "tab/core-studio/t99" })
            await Reject(new(token));
        await p.PollRemote(RemoteId, "studio", "unreachable");
        await Reject(remote);
        await p.PollRemote("replacement", "studio");
        Assert.AreEqual(Local, mux.CurrentSnapshot.Sessions.Values.Single().DisplayLocator);
        await p.TerminalEvent(81, Remote, "created", Peer.Owned(Remote));
        Assert.AreNotEqual(remote, Tab(mux, Remote)); // Same displayed address, different machine.
        await Reject(remote);
        await p.Fence();
    }

    [TestMethod]
    public async Task RefusalCompletesOnlyTheKillWhileOtherRpcsInterleave()
    {
        using var p = new Peer(); await using var mux = await Open(p, docs: true);
        int doc1 = await p.ReadDocument(), doc2 = await p.ReadDocument(RemoteId);
        var close = mux.CloseTabAsync(Tab(mux, Remote));
        int killId = await ExpectKill(p, RemoteId + "/" + Local);
        var viewer = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        int attachId = (await p.Request("terminal.attach")).Id;
        var launch = mux.CreateSpaceAsync(new("peer"));
        int runId = (await p.Request("terminal.run")).Id;
        Assert.AreEqual(5, new[] { doc1, doc2, killId, attachId, runId }.Distinct().Count());
        await p.Attached(attachId); await p.Refuse(doc2); await p.Reply(doc1, new { }); await p.Fence();
        Assert.IsTrue(await viewer.Ready.WaitAsync(Limit)); Assert.IsFalse(close.IsCompleted);

        await p.Refuse(killId, message: "private RPC text");
        Assert.AreEqual(new CloseResult.Failed("herdr-core refused terminal.kill. Check the program's state."),
            await close.WaitAsync(Limit));
        Assert.IsFalse(launch.IsCompleted);
        await p.Refuse(runId);
        Assert.IsInstanceOfType<CreateResult.Failed>(await launch.WaitAsync(Limit));
        Assert.AreEqual(2, mux.CurrentSnapshot.Sessions.Count);
        viewer.Focus(true); CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 4));
        var next = mux.CloseTabAsync(Tab(mux, Local));
        int nextId = await ExpectKill(p, Local); Assert.AreNotEqual(killId, nextId);
        await p.Reply(nextId, new { });
        Assert.AreEqual(new CloseResult.Accepted(), await next.WaitAsync(Limit));
        await p.Detach(viewer, 4);
    }

    public enum ReplyDefect { WrongId, Ambiguous, InvalidResult }

    [TestMethod, DataRow(ReplyDefect.WrongId), DataRow(ReplyDefect.Ambiguous), DataRow(ReplyDefect.InvalidResult)]
    public async Task WrongIdOrMalformedReplyCannotAcknowledgeTheKill(ReplyDefect defect)
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var close = mux.CloseTabAsync(Tab(mux, Local));
        int id = await ExpectKill(p, Local);
        if (defect == ReplyDefect.WrongId) await p.Reply(id + 2, new { });
        else if (defect == ReplyDefect.InvalidResult) await p.Reply(id, "private text");
        else await p.Write(0, 0, JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id,
            result = new { }, error = new { code = -32000, message = "ambiguous" } }));
        Assert.AreEqual(new CloseResult.Disconnected(), await close.WaitAsync(Limit));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        StringAssert.StartsWith(mux.CurrentSnapshot.Status!, "Connection lost");
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task PendingCloseWaitsForEndedPublicationAndSignalOnLossOrDisposal(bool dispose)
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var tab = Tab(mux, Local);
        var cursor = mux.OpenCursor();
        var close = mux.CloseTabAsync(tab);
        await ExpectKill(p, Local);
        using var signal = new CallbackGate();
        mux.SnapshotChanged += () => { if (mux.CurrentSnapshot.Connection == ConnectionState.Ended) signal.Block(); };
        var closing = Task.CompletedTask;
        Task<CloseResult> racing;
        Task<CreateResult> create;
        try
        {
            if (dispose) closing = mux.DisposeAsync().AsTask(); else p.Dispose();
            await signal.Entered.WaitAsync(Limit);
            Assert.IsTrue(cursor.TryAdvance(out var terminal));
            Assert.AreSame(mux.CurrentSnapshot, terminal);
            Assert.AreEqual(ConnectionState.Ended, terminal.Connection);
            racing = mux.CloseTabAsync(tab);
            create = mux.CreateSpaceAsync(new("peer"));
            Assert.IsFalse(create.IsCompleted);
            Assert.IsFalse(racing.IsCompleted);
            Assert.IsFalse(close.IsCompleted);
        }
        finally { signal.Release(); }
        Assert.AreEqual(new CloseResult.Disconnected(), await close.WaitAsync(Limit));
        Assert.AreEqual(new CloseResult.Disconnected(), await racing.WaitAsync(Limit));
        Assert.AreEqual(new CreateResult.Disconnected(), await create.WaitAsync(Limit));
        await closing.WaitAsync(Limit);
        var retry = mux.CloseTabAsync(tab);
        Assert.IsTrue(retry.IsCompletedSuccessfully);
        Assert.AreEqual(new CloseResult.Disconnected(), await retry);
    }

    [TestMethod]
    public async Task DisposalWinsOverAnAcknowledgmentDuringAttachmentTeardown()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        await p.Attach(mux);
        var close = mux.CloseTabAsync(Tab(mux, Remote));
        int id = await ExpectKill(p, RemoteId + "/" + Local);
        var disposing = mux.DisposeAsync();
        await p.Expect(4, 2);
        await p.Reply(id, new { });
        await p.Write(4, 2, []);
        Assert.AreEqual(new CloseResult.Disconnected(), await close.WaitAsync(Limit));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        await disposing.AsTask().WaitAsync(Limit);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task StoppingTakesPrecedenceOverUnsupportedOrMalformedClose(bool supportsKill)
    {
        using var p = new Peer();
        await using IMultiplexer mux = supportsKill ? await Open(p) : new HerdrCoreMultiplexer(await p.Connect());
        await p.Attach(mux);
        var disposing = mux.DisposeAsync();
        await p.Expect(4, 2);
        var close = mux.CloseTabAsync(new("malformed"));
        await p.Write(4, 2, []);
        Assert.AreEqual(new CloseResult.Disconnected(), await close.WaitAsync(Limit));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        await disposing.AsTask().WaitAsync(Limit);
    }

    [TestMethod]
    public async Task UnansweredKillHoldsTheSingleSlotUntilALateAcceptance()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var close = mux.CloseTabAsync(Tab(mux, Remote));
        int id = await ExpectKill(p, RemoteId + "/" + Local);
        async Task NoOverlap() => Assert.AreEqual(new CloseResult.Failed("A terminal.kill request is already awaiting confirmation."),
            await mux.CloseTabAsync(Tab(mux, Local)).WaitAsync(Limit));
        await NoOverlap(); await p.Fence();
        // Cross the shell's feedback deadline. Only the usual machine poll is due.
        p.Clock.Advance(TimeSpan.FromSeconds(11));
        await p.ListMachines(Peer.Machine());
        await NoOverlap(); await p.Fence();
        Assert.IsFalse(close.IsCompleted);
        await p.Reply(id, new { });
        Assert.AreEqual(new CloseResult.Accepted(), await close.WaitAsync(Limit));
        await p.Fence(); Assert.AreEqual(2, mux.CurrentSnapshot.Sessions.Count);
        var next = mux.CloseTabAsync(Tab(mux, Local));
        int nextId = await ExpectKill(p, Local);
        Assert.AreNotEqual(id, nextId); await p.Reply(nextId, new { });
        Assert.AreEqual(new CloseResult.Accepted(), await next.WaitAsync(Limit));
    }
}
