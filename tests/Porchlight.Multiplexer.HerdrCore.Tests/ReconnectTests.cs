using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class ReconnectTests
{
    static readonly MachineId Studio = new(Peer.Studio), Other = new("core-other");
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    static readonly object Offline = Peer.Machine(state: "needs_login");

    static async Task<IMultiplexer> Open(Peer p, bool supported = true, params object[] machines)
    {
        var opening = p.Open();
        await p.Hello(machines: true, kill: true, run: true, customize: hello => {
            if (supported) hello["methods"]!.AsArray().Add("machine.connect");
        });
        await p.ListMachines(machines.Length == 0 ? [Offline] : machines);
        await p.Reply((await p.Request("events.subscribe")).Id, new { channel = 9, seq = 80, terminals = new[] { Peer.Owned() } });
        return new HerdrCoreMultiplexer(await opening.WaitAsync(Limit));
    }

    static async Task<int> ExpectConnect(Peer p, string alias = "studio")
    {
        var (id, args) = await p.Request("machine.connect");
        var target = args.EnumerateObject().Single();
        Assert.AreEqual("machine", target.Name);
        Assert.AreEqual(alias, target.Value.GetString());
        return id;
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task OfflineRelayTimeoutAllowsReconnectWhileTheChannelIsReserved(bool loseGateway)
    {
        using var p = new Peer();
        await using var mux = await Open(p, true, Peer.Machine());
        const string remote = "studio/t8";
        await p.TerminalEvent(81, remote, "created", Peer.Owned(remote));
        var target = mux.SessionId(remote);
        var relay = await p.Attach(mux, address: remote);
        await p.DropRelay(4);
        p.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await relay.Completion.WaitAsync(Limit)).Kind);

        var retry = mux.ReconnectMachineAsync(Studio);
        int id = await ExpectConnect(p);
        await p.ListMachines(Peer.Machine(state: "unreachable"));
        if (loseGateway)
        {
            p.Dispose();
            Assert.AreEqual(new ReconnectResult.Disconnected(), await retry.WaitAsync(Limit));
            Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
            return;
        }
        await p.Reply(id, Peer.Machine());
        Assert.AreEqual(new ReconnectResult.Accepted(), await retry.WaitAsync(Limit));
        await p.ListMachines(Peer.Machine());
        await p.Fence();
        Assert.IsNotNull(mux.CurrentSnapshot.FindPlacement(target));
        var denied = mux.Attach(target, new(24, 80), new TestOutput());
        Assert.AreEqual(AttachmentEndKind.Unavailable, (await denied.Completion.WaitAsync(Limit)).Kind);

        await p.Write(4, 2, []); // Only the late CLOSE permits reuse of channel 4.
        await p.Fence();
        var local = await p.Attach(mux);
        await p.Detach(local, 4);
    }

    [TestMethod]
    public async Task UnsupportedReconnectRefusesOfflineMachinesWithoutDispatch()
    {
        using var p = new Peer(); await using var mux = await Open(p, supported: false);
        var retry = mux.ReconnectMachineAsync(Studio);
        await p.Fence();
        Assert.AreEqual(new ReconnectResult.Failed("This core does not support reconnecting machines."), await retry.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task RejectsLocalUnknownAliasAndDialingTargetsAndLeavesHealthyRoutesAlone()
    {
        using var p = new Peer(); await using var mux = await Open(p, true, Peer.Machine(state: "connecting"));
        foreach (var target in new MachineId[] { new("peer"), new("missing"), new("studio"), Studio })
        {
            var retry = mux.ReconnectMachineAsync(target);
            await p.Fence();
            Assert.IsInstanceOfType<ReconnectResult.Failed>(await retry.WaitAsync(Limit));
        }
        await p.PollRemote(Peer.Studio, "studio");
        var healthy = mux.ReconnectMachineAsync(Studio);
        await p.Fence();
        Assert.AreEqual(new ReconnectResult.Accepted(), await healthy.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task OneSlotPerMachineIndependentOfLaunchAndKillWithOneCoalescedPoll()
    {
        using var p = new Peer();
        var other = Peer.Machine("other", Other.Value, "unavailable");
        await using var mux = await Open(p, true, Offline, other);
        var first = mux.ReconnectMachineAsync(Studio);
        int studioRequestId = await ExpectConnect(p);
        await p.Call("machine.list");
        Assert.IsInstanceOfType<ReconnectResult.Failed>(await mux.ReconnectMachineAsync(Studio).WaitAsync(Limit));
        var second = mux.ReconnectMachineAsync(Other);
        int otherRequestId = await ExpectConnect(p, "other");
        var launch = mux.CreateSpaceAsync(new("peer"));
        int run = (await p.Request("terminal.run")).Id;
        var close = mux.CloseTabAsync(mux.CurrentSnapshot.FindPlacement(mux.SessionId())!.Tab.Id);
        int kill = (await p.Request("terminal.kill")).Id;
        await p.Refuse(run);
        await p.Reply(kill, new { });
        Assert.IsInstanceOfType<CreateResult.Failed>(await launch.WaitAsync(Limit));
        Assert.AreEqual(new CloseResult.Accepted(), await close.WaitAsync(Limit));
        Assert.IsFalse(first.IsCompleted || second.IsCompleted);
        await p.Reply(otherRequestId, other);
        Assert.AreEqual(new ReconnectResult.Accepted(), await second.WaitAsync(Limit));
        Assert.IsFalse(first.IsCompleted);
        await p.Reply(studioRequestId, Offline);
        Assert.AreEqual(new ReconnectResult.Accepted(), await first.WaitAsync(Limit));
        await p.Fence(); // Still waiting on the dispatch listing; no overlapping poll.
        await p.ReplyMachines(Offline, other);
        await p.ListMachines(Offline, other);
        await p.Fence();
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task RefusalOrAliasReassignmentRefreshesWithoutRetargeting(bool refused)
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var retry = mux.ReconnectMachineAsync(Studio);
        int id = await ExpectConnect(p);
        await p.ListMachines(Offline);
        await p.Fence();
        var replacement = Peer.Machine(id: Other.Value);
        if (refused) await p.Refuse(id, "machine_unknown", "private RPC text");
        else await p.Reply(id, replacement);
        Assert.AreEqual(new ReconnectResult.Failed("Could not confirm the reconnect request. Check the machine and try again."),
            await retry.WaitAsync(Limit));
        await p.ListMachines(replacement);
        await p.Fence();
        Assert.IsNull(mux.CurrentSnapshot.FindMachine(Studio));
        Assert.AreEqual(MachineState.Connected, mux.CurrentSnapshot.FindMachine(Other)!.State);
        Assert.IsInstanceOfType<ReconnectResult.Failed>(await mux.ReconnectMachineAsync(Studio).WaitAsync(Limit));
        await p.Fence();
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("{\"state\":\"connected\"}")]
    [DataRow("{\"id\":\"bad/id\",\"state\":\"connecting\"}")]
    [DataRow("{\"id\":\"core-studio\"}")]
    [DataRow("{\"id\":\"core-studio\",\"state\":12}")]
    [DataRow("{\"id\":\"core-studio\",\"state\":\" \"}")]
    public async Task MalformedMachineViewsEndTheConnection(string json)
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var retry = mux.ReconnectMachineAsync(Studio);
        int id = await ExpectConnect(p);
        await p.Call("machine.list");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        await p.Reply(id, doc.RootElement);
        Assert.AreEqual(new ReconnectResult.Disconnected(), await retry.WaitAsync(Limit));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        StringAssert.StartsWith(mux.CurrentSnapshot.Status!, "Connection lost");
    }

    [TestMethod]
    public async Task DialContinuingAfterReplyUsesTheConnectingCadence()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var retry = mux.ReconnectMachineAsync(Studio);
        int id = await ExpectConnect(p);
        var dialing = Peer.Machine(state: "connecting");
        await p.ListMachines(dialing);
        await p.Reply(id, dialing);
        Assert.AreEqual(new ReconnectResult.Accepted(), await retry.WaitAsync(Limit));
        await p.ListMachines(dialing);
        await p.Fence();
        Assert.AreEqual(MachineState.Connecting, mux.CurrentSnapshot.FindMachine(Studio)!.State);
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        await p.ListMachines(Peer.Machine());
        await p.Fence();
        Assert.AreEqual(MachineState.Connected, mux.CurrentSnapshot.FindMachine(Studio)!.State);
    }

    [TestMethod]
    public async Task ConnectingRejectsSynchronouslyWithoutChangingStartup()
    {
        using var p = new Peer();
        await using IMultiplexer mux = HerdrCoreMultiplexer.Open(new(Pipe: p.PipePath),
            new LaunchIo(_ => null, _ => null, (_, _, ct) => p.OpenStreamAsync(ct)!,
                (_, _, _) => throw new InvalidOperationException()), p.Clock);
        await p.ReadHelloRequestAsync();
        var initial = mux.CurrentSnapshot;
        Assert.AreEqual(ConnectionState.Connecting, initial.Connection);
        Assert.ThrowsExactly<ArgumentException>(() => { _ = mux.ReconnectMachineAsync(default); });
        var retry = mux.ReconnectMachineAsync(Studio);
        Assert.IsTrue(retry.IsCompletedSuccessfully);
        Assert.AreEqual(new ReconnectResult.Disconnected(), await retry);
        Assert.AreSame(initial, mux.CurrentSnapshot);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task EveryRetryWaitsForEndedAndItsSignalOnLossOrDisposal(bool dispose)
    {
        using var p = new Peer(); await using var mux = await Open(p, true, Offline, Peer.Machine("other", Other.Value, "unreachable"));
        var cursor = mux.OpenCursor();
        var first = mux.ReconnectMachineAsync(Studio);
        var second = mux.ReconnectMachineAsync(Other);
        await ExpectConnect(p);
        await p.Call("machine.list");
        await ExpectConnect(p, "other");
        using var signal = new CallbackGate();
        mux.SnapshotChanged += () => { if (mux.CurrentSnapshot.Connection == ConnectionState.Ended) signal.Block(); };
        var closing = Task.CompletedTask;
        Task<ReconnectResult> racing;
        try
        {
            if (dispose) closing = mux.DisposeAsync().AsTask(); else p.Dispose();
            await signal.Entered.WaitAsync(Limit);
            Assert.IsTrue(cursor.TryAdvance(out var terminal));
            Assert.AreSame(mux.CurrentSnapshot, terminal);
            Assert.AreEqual(ConnectionState.Ended, terminal.Connection);
            racing = mux.ReconnectMachineAsync(Studio);
            Assert.IsFalse(first.IsCompleted || second.IsCompleted || racing.IsCompleted);
        }
        finally { signal.Release(); }
        foreach (var retry in new[] { first, second, racing })
            Assert.AreEqual(new ReconnectResult.Disconnected(), await retry.WaitAsync(Limit));
        await closing.WaitAsync(Limit);
        var after = mux.ReconnectMachineAsync(Studio);
        Assert.IsTrue(after.IsCompletedSuccessfully);
        Assert.AreEqual(new ReconnectResult.Disconnected(), await after);
    }

    [TestMethod]
    public async Task DispatchListingCanBeatTheDialWithoutDelayingTheNextCheck()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var retry = mux.ReconnectMachineAsync(Studio);
        int id = await ExpectConnect(p);
        await p.ListMachines(Offline);
        await p.Fence();
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        var dialing = Peer.Machine(state: "connecting");
        await p.ListMachines(dialing);
        await p.Fence();
        Assert.AreEqual(MachineState.Connecting, mux.CurrentSnapshot.FindMachine(Studio)!.State);
        await p.Reply(id, Offline);
        await p.ListMachines(Offline);
        await p.Fence();
        Assert.AreEqual(new ReconnectResult.Accepted(), await retry.WaitAsync(Limit));
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        await p.Fence(); // No longer on the fast cadence.
    }

    [TestMethod]
    public async Task ContinuingDialCannotBeRestartedThroughAnOlderOfflineListing()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        var retry = mux.ReconnectMachineAsync(Studio);
        int id = await ExpectConnect(p);
        await p.Call("machine.list");
        await p.Reply(id, Peer.Machine(state: "connecting"));
        Assert.AreEqual(new ReconnectResult.Accepted(), await retry.WaitAsync(Limit));
        async Task CannotRestart()
        {
            Assert.IsTrue(mux.CurrentSnapshot.FindMachine(Studio)!.IsReconnectEligible);
            var duplicate = mux.ReconnectMachineAsync(Studio);
            await p.Fence();
            Assert.IsInstanceOfType<ReconnectResult.Failed>(await duplicate.WaitAsync(Limit));
        }
        await CannotRestart();
        await p.ReplyMachines(Offline);
        await p.Call("machine.list");
        await CannotRestart(); // The completed listing predates the timeout reply.
        await p.ReplyMachines(Offline);
        await p.Fence();
        var next = mux.ReconnectMachineAsync(Studio);
        int nextId = await ExpectConnect(p);
        await p.ListMachines(Offline);
        await p.Reply(nextId, Offline);
        Assert.AreEqual(new ReconnectResult.Accepted(), await next.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task UsesConfirmedAliasAndObservesHealthOnlyThroughFreshListings()
    {
        using var p = new Peer(); await using var mux = await Open(p);
        await p.PollRemote(Peer.Studio, "new-name", "needs_update");
        var retry = mux.ReconnectMachineAsync(Studio);
        int id = await ExpectConnect(p, "new-name");
        await p.ListMachines(Peer.Machine("new-name", state: "connecting"));
        await p.Fence();
        Assert.AreEqual(MachineState.Connecting, mux.CurrentSnapshot.FindMachine(Studio)!.State);
        Assert.IsFalse(retry.IsCompleted);

        await p.Reply(id, Peer.Machine("new-name"));
        Assert.AreEqual(new ReconnectResult.Accepted(), await retry.WaitAsync(Limit));
        Assert.AreEqual(MachineState.Connecting, mux.CurrentSnapshot.FindMachine(Studio)!.State);
        await p.ListMachines(Peer.Machine("new-name", state: "unreachable"));
        await p.Fence();
        Assert.AreEqual(MachineState.Unavailable, mux.CurrentSnapshot.FindMachine(Studio)!.State);
        StringAssert.Contains(mux.CurrentSnapshot.FindMachine(Studio)!.OfflineGuidance!, "unreachable");
    }
}
