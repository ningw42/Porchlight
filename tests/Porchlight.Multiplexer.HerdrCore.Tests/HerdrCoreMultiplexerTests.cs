using Microsoft.VisualStudio.TestTools.UnitTesting;
using Status = Porchlight.Multiplexer.AgentStatus;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class HerdrCoreMultiplexerTests
{
    [TestMethod]
    public async Task DisconnectPublishesBeforeRenderersButDisposalJoinsThem()
    {
        using var peer = new Peer();
        using var renderer = new BlockedOutput();
        var session = await peer.Connect();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        await peer.Attach(mux, renderer);
        var timeout = TimeSpan.FromSeconds(4);
        Task closing;
        try
        {
            await peer.Write(4, 0, "busy"u8.ToArray());
            await renderer.Entered.WaitAsync(timeout);
            peer.Dispose();
            var end = await session.GatewayEnded.WaitAsync(timeout);
            Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
            Assert.AreEqual(end.Message, mux.CurrentSnapshot.Status);
            closing = mux.DisposeAsync().AsTask();
            Assert.IsFalse(closing.IsCompleted);
            Assert.IsFalse(mux.DisposeAsync().IsCompleted);
        }
        finally { renderer.Release(); }
        await closing.WaitAsync(timeout);
        Assert.IsTrue(session.Completion.IsCompleted);
    }

    [TestMethod]
    public async Task DisposalJoinsInFlightWatchNotificationsEvenAfterGatewayLoss()
    {
        using var peer = new Peer();
        var session = await peer.OpenSnapshot([Unread()], docs: false);
        await using var mux = new HerdrCoreMultiplexer(session);
        var target = mux.SessionId("t1");
        await peer.Attach(mux, address: "t1");
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(4);
        mux.SnapshotChanged += () => {
            if (entered.TrySetResult()) resume.Wait(timeout);
        };
        try
        {
            mux.Watch(target);
            await entered.Task.WaitAsync(timeout);
            peer.Dispose();
            await session.GatewayEnded.WaitAsync(timeout);
            await session.Completion.WaitAsync(timeout);
            Assert.IsFalse(mux.DisposeAsync().IsCompleted);
        }
        finally { resume.Set(); }
        await mux.DisposeAsync().AsTask().WaitAsync(timeout);
    }

    [TestMethod]
    public async Task AttentionValidatesIdsAndDrainsEmptyAcrossTheConnectionLifetime()
    {
        using var peer = new Peer();
        await using IMultiplexer mux = OpenPeer(peer);
        var changes = mux.Observe();
        Check(ConnectionState.Connecting);
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        await changes();
        Check(ConnectionState.Connected);
        peer.Dispose();
        await changes();
        Check(ConnectionState.Ended);
        await mux.DisposeAsync();
        Check(ConnectionState.Ended);

        void Check(ConnectionState state)
        {
            Assert.AreEqual(state, mux.CurrentSnapshot.Connection);
            Assert.ThrowsExactly<ArgumentException>(() => mux.Watch(default(TerminalSessionId)));
            mux.Watch(new("foreign"));
            mux.Watch(null);
            Assert.IsTrue(mux.DrainAttention().IsEmpty);
        }
    }

    [TestMethod]
    public async Task LaunchColorsSetBeforeBindingReachLocalRunWithoutPublishingOrSendingViewPixels()
    {
        using var peer = new Peer();
        await using IMultiplexer mux = OpenPeer(peer);
        var changes = mux.Observe();
        var display = new TerminalDisplay(new(205, 214, 244), new(30, 30, 46), new(0, 1, 255), new(9, 21));
        SetDefaults();
        await peer.Hello(run: true);
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        await changes();
        var launch = mux.CreateSpaceAsync(new("peer"));
        var (id, args) = await peer.Request("terminal.run");
        var colors = args.GetProperty("display");
        Assert.AreEqual("#cdd6f4", colors.GetProperty("fg").GetString());
        Assert.AreEqual("#1e1e2e", colors.GetProperty("bg").GetString());
        Assert.AreEqual("#0001ff", colors.GetProperty("cursor").GetString());
        Assert.IsFalse(colors.TryGetProperty("cell", out _));
        await peer.Refuse(id);
        Assert.IsInstanceOfType<CreateResult.Failed>(await launch);
        SetDefaults();
        await peer.Fence();
        await mux.DisposeAsync();
        SetDefaults();

        void SetDefaults()
        {
            var before = mux.CurrentSnapshot;
            Assert.ThrowsExactly<ArgumentNullException>(() => mux.SetLaunchDisplay(null!));
            mux.SetLaunchDisplay(display);
            Assert.AreSame(before, mux.CurrentSnapshot);
        }
    }

    [TestMethod]
    public async Task ColdStartPublishesProgressThenTheLiveCatalog()
    {
        using var peer = new Peer();
        int attempts = 0;
        var absent = new TaskCompletionSource<Stream?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var io = new LaunchIo(key => key switch { "HC_SOCKET" => peer.PipePath, "PATH" => @"C:\tools", _ => null },
            _ => null, async (_, _, ct) => ++attempts == 1 ? await absent.Task.WaitAsync(ct) : await peer.OpenStreamAsync(ct),
            (_, command, _) => Task.FromResult<HcRunResult>(new HcRunResult.Exited(0, "hc test")));
        await using var mux = HerdrCoreMultiplexer.Open(new(), io, peer.Clock);
        var changes = mux.Observe();
        var cursor = mux.OpenCursor();
        var initial = mux.CurrentSnapshot;
        Assert.AreSame(initial, cursor.Current);
        Assert.AreEqual(ConnectionState.Connecting, initial.Connection);
        Assert.AreEqual(1L, initial.Revision);
        Assert.IsNull(initial.Status);
        Assert.AreEqual(new CreateResult.Disconnected(), await mux.CreateSpaceAsync(new("peer")));
        Assert.AreEqual(new CreateResult.Disconnected(), await mux.CreateTabAsync(new("peer/work")));
        Assert.AreSame(initial, mux.CurrentSnapshot);
        absent.SetResult(null);
        var progress = await changes();
        Assert.AreEqual(ConnectionState.Connecting, progress.Connection);
        Assert.AreEqual("Starting herdr-core…", progress.Status);
        Assert.AreEqual(2L, progress.Revision);
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        var live = await changes();
        Assert.AreEqual(ConnectionState.Connected, live.Connection);
        Assert.AreEqual(3L, live.Revision);
        Assert.IsNull(live.Status);
        Assert.IsNull(live.Launch);
        Assert.AreEqual(3L, live.Machines.Single().AddedRevision);
        Assert.IsTrue(cursor.TryAdvance(out var next));
        Assert.AreSame(progress, next);
        Assert.IsTrue(cursor.TryAdvance(out next));
        Assert.AreSame(live, next);
        await mux.DisposeAsync();
        await peer.ExpectEnd();
    }

    [TestMethod]
    [DataRow(false, "Access denied. Run as the core's desktop user and verify its pipe.")]
    [DataRow(true, "Cannot connect to the configured gateway.")]
    public async Task StartupFailurePublishesOnlyClientAuthoredDiagnostics(bool unexpected, string expected)
    {
        using var peer = new Peer();
        var opening = new TaskCompletionSource<Stream?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var io = new LaunchIo(_ => null, _ => null, (_, _, _) => opening.Task, (_, _, _) => throw new InvalidOperationException());
        await using var mux = HerdrCoreMultiplexer.Open(new(Pipe: peer.PipePath), io, peer.Clock);
        var changes = mux.Observe();
        opening.SetException(unexpected ? new InvalidOperationException("private text") : new UnauthorizedAccessException("OS text"));
        var failure = await changes();
        Assert.AreEqual(ConnectionState.Ended, failure.Connection);
        Assert.AreEqual(expected, failure.Status);
        await mux.DisposeAsync();
        Assert.AreSame(failure, mux.CurrentSnapshot);
    }

    [TestMethod]
    public async Task CloseAndCreateWaitForTheStartupFailureSignalWithoutABoundSession()
    {
        using var peer = new Peer();
        await using var mux = OpenPeer(peer);
        using var signal = new CallbackGate();
        var cursor = mux.OpenCursor();
        var timeout = TimeSpan.FromSeconds(4);
        mux.SnapshotChanged += signal.Block;
        Task<CloseResult> close;
        Task<CreateResult> create;
        try
        {
            await peer.Hello(generation: 2);
            await signal.Entered.WaitAsync(timeout);
            Assert.IsTrue(cursor.TryAdvance(out var failure));
            Assert.AreEqual(ConnectionState.Ended, failure.Connection);
            Assert.AreSame(failure, mux.CurrentSnapshot);
            close = mux.CloseTabAsync(new("tab/peer/t1"));
            create = mux.CreateTabAsync(new("peer/work"));
            Assert.IsFalse(close.IsCompleted);
            Assert.IsFalse(create.IsCompleted);
        }
        finally { signal.Release(); }
        Assert.AreEqual(new CloseResult.Disconnected(), await close.WaitAsync(timeout));
        Assert.AreEqual(new CreateResult.Disconnected(), await create.WaitAsync(timeout));
    }

    [TestMethod]
    public async Task DisposalDisablesCommandsWhileTheInitialLiveSignalIsStillRunning()
    {
        using var peer = new Peer();
        await using var mux = OpenPeer(peer);
        using var signal = new CallbackGate();
        var timeout = TimeSpan.FromSeconds(4);
        mux.SnapshotChanged += () => { if (mux.CurrentSnapshot.Connection == ConnectionState.Connected) signal.Block(); };
        await peer.Hello(label: true);
        await peer.Reply((await peer.Request("events.subscribe")).Id, new { channel = 9, seq = 80, terminals = new[] { Unread() } });
        Task<CreateResult> space, tab;
        Task<CloseResult> close;
        Task shutdown;
        try
        {
            await signal.Entered.WaitAsync(timeout);
            var live = mux.CurrentSnapshot;
            var agent = live.Agents.Single();
            Assert.AreEqual(Status.Done, agent.Status);
            shutdown = mux.DisposeAsync().AsTask();
            Assert.ThrowsExactly<ArgumentException>(() => mux.Watch(default(TerminalSessionId)));
            mux.Watch(agent.SessionId);
            mux.Watch(null);
            Assert.AreSame(live, mux.CurrentSnapshot);
            Assert.IsEmpty(mux.DrainAttention());
            close = mux.CloseTabAsync(live.FindPlacement(agent.SessionId)!.Tab.Id);
            space = mux.CreateSpaceAsync(new("invalid/machine"));
            tab = mux.CreateTabAsync(new("invalid-space"));
            var attachment = mux.Attach(new("foreign"), new(24, 80), new TestOutput());
            Assert.AreEqual(AttachmentEndKind.Disconnected, (await attachment.Completion.WaitAsync(timeout)).Kind);
            Assert.IsFalse(close.IsCompleted);
            Assert.IsFalse(space.IsCompleted);
            Assert.IsFalse(tab.IsCompleted);
        }
        finally { signal.Release(); }
        Assert.AreEqual(new CloseResult.Disconnected(), await close.WaitAsync(timeout));
        Assert.AreEqual(new CreateResult.Disconnected(), await space.WaitAsync(timeout));
        Assert.AreEqual(new CreateResult.Disconnected(), await tab.WaitAsync(timeout));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        await shutdown.WaitAsync(timeout);
    }

    [TestMethod]
    public async Task ClosingDuringNegotiationCancelsStartupAndReleasesThePipeWithoutReportingFailure()
    {
        using var peer = new Peer();
        await using var mux = OpenPeer(peer);
        var initial = mux.CurrentSnapshot;
        await peer.ReadHelloRequestAsync();
        await mux.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        await peer.ExpectEnd();
        Assert.AreSame(initial, mux.CurrentSnapshot);
    }

    [TestMethod]
    [DataRow("studio", null, Peer.Studio, null)]
    [DataRow(null, "studio/t2", Peer.Studio, "t2")]
    [DataRow(null, "studio/t9", Peer.Studio, "t9")]
    [DataRow(null, "t2", "peer", "t2")]
    [DataRow("studio", "t2", Peer.Studio, null)]
    [DataRow("test", "studio/t2", "peer", null)]
    [DataRow(null, "core-studio/t2", null, null)]
    [DataRow(null, "test/t2", "peer", null)]
    [DataRow(null, "studio/invalid", Peer.Studio, null)]
    [DataRow(null, "invalid", "peer", null)]
    [DataRow("lab", null, null, null)]
    public async Task LaunchBindsOnlyOnceByNameAndRejectsMismatchedAddresses(string? machine, string? select,
        string? owner, string? terminal)
    {
        using var peer = new Peer();
        var session = await peer.OpenSnapshot([Peer.Owned("studio/t2"), Peer.Owned("t2")], docs: false, remote: true);
        await using var mux = new HerdrCoreMultiplexer(session, new(Machine: machine, Select: select));
        var expected = new LaunchTarget(owner == null ? null : new MachineId(owner),
            terminal == null ? null : new TerminalSessionId($"session/{owner}/{terminal}"), Exact: select != null);
        Assert.AreEqual(expected, mux.CurrentSnapshot.Launch);
        await peer.PollRemote(Peer.Studio, "lab");
        Assert.AreEqual(expected, mux.CurrentSnapshot.Launch);
    }

    [TestMethod]
    [DataRow(null, "studio/t6", true)]
    [DataRow(null, "studio/t9", false)]
    [DataRow("studio", "t1", false)]
    [DataRow("studio", null, true)]
    public async Task LaunchWaitsOnlyForItsOwnPlacementOrMachineLayout(string? machine, string? select, bool pending)
    {
        using var peer = new Peer();
        var session = await peer.OpenSnapshot([Peer.Target("t1"),
            new { address = "studio/t6", state = "live", parent = "t1" }], docs: true, remote: true);
        await using var mux = new HerdrCoreMultiplexer(session, new(Machine: machine, Select: select));
        var initial = mux.CurrentSnapshot;
        Assert.IsTrue(initial.Machines.All(m => m.Settling));
        Assert.IsEmpty(initial.Sessions);
        Assert.AreEqual(pending, initial.Launch!.Settling);
        int local = await peer.ReadDocument();
        int remote = await peer.ReadDocument(Peer.Studio);
        await peer.Reply(local, Peer.Layout(Peer.Space("work", "", "t1")));
        await peer.Fence();
        var placed = mux.CurrentSnapshot;
        Assert.IsFalse(placed.Machines.First().Settling);
        Assert.IsTrue(placed.Machines.Last().Settling);
        Assert.AreEqual(select == null, placed.Launch!.Settling);
        if (select == "studio/t6") Assert.AreEqual(placed.Backstage.Single().SessionId, placed.Launch.Session);
        await peer.Reply(remote, Peer.Layout());
        await peer.Fence();
        Assert.IsFalse(mux.CurrentSnapshot.Launch!.Settling);
    }

    [TestMethod]
    public async Task EmptySpaceSettlesWhenTheDeadTabProbeConfirmsRetention()
    {
        using var peer = new Peer();
        var session = await peer.OpenSnapshot([], docs: true, save: true, terminalGet: true);
        await using var mux = new HerdrCoreMultiplexer(session);
        await peer.ReplyLayout(Peer.Space("work", "", "t1"));
        int probe = (await peer.Request("terminal.get")).Id;
        await peer.Fence();
        var pending = mux.CurrentSnapshot.Machines.Single().Spaces.Single();
        Assert.IsTrue(pending.Settling);
        await peer.Reply(probe, new { reason = "holder_lost", keep = true });
        await peer.Fence();
        Assert.IsFalse(mux.CurrentSnapshot.FindSpace(pending.Id)!.Settling);
    }

    [TestMethod]
    [DataRow("config")]
    [DataRow("probe")]
    [DataRow("starter")]
    public async Task DisposalJoinsStartupWorkersEvenAfterTheConnectorTimesOut(string phase)
    {
        using var peer = new Peer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(4);
        var io = new LaunchIo(key => key switch {
            "HC_SOCKET" when phase != "config" => peer.PipePath,
            "XDG_CONFIG_HOME" => @"C:\config", "PATH" => @"C:\tools", _ => null
        }, _ => {
            entered.SetResult();
            release.Task.Wait(timeout);
            return null;
        }, (_, _, _) => Task.FromResult<Stream?>(null), async (_, command, _) => {
            if (phase == "probe" || command == HcCommand.Connect)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return new HcRunResult.Exited(0, "hc test");
        });
        await using var mux = HerdrCoreMultiplexer.Open(new(), io, peer.Clock);
        var changes = mux.Observe();
        try
        {
            await entered.Task.WaitAsync(timeout);
            peer.Clock.Advance(TimeSpan.FromSeconds(46));
            while (mux.CurrentSnapshot.Connection != ConnectionState.Ended) await changes();
            Assert.IsFalse(mux.DisposeAsync().IsCompleted, "Timed-out work must still be joined on close.");
        }
        finally { release.SetResult(); }
        await mux.DisposeAsync().AsTask().WaitAsync(timeout);
    }

    [TestMethod]
    public async Task ImmediateDisconnectCannotOvertakeTheInitialPublication()
    {
        using var peer = new Peer();
        await using var mux = OpenPeer(peer);
        var changes = mux.Observe();
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(4);
        mux.SnapshotChanged += () => {
            if (mux.CurrentSnapshot.Connection == ConnectionState.Connected) resume.Wait(timeout);
        };
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        Task<MultiplexerSnapshot> disconnected;
        try
        {
            Assert.AreEqual(ConnectionState.Connected, (await changes()).Connection);
            disconnected = changes();
            await peer.Write(77, 2, []); // Invalid channel while the initial notification is in flight.
            Assert.IsFalse(disconnected.Wait(TimeSpan.FromMilliseconds(150)));
        }
        finally { resume.Set(); }
        var end = await disconnected;
        Assert.AreEqual(ConnectionState.Ended, end.Connection);
        StringAssert.StartsWith(end.Status!, "Connection lost");
    }

    [TestMethod]
    public async Task AnObserverFailureCannotInterruptStartupOrTeardown()
    {
        using var peer = new Peer();
        var mux = OpenPeer(peer);
        mux.SnapshotChanged += () => throw new InvalidOperationException("observer failed");
        var changes = mux.Observe();
        await peer.Hello();
        await peer.Call("events.subscribe");
        await peer.Subscribe();
        try { Assert.AreEqual(ConnectionState.Connected, (await changes()).Connection); }
        finally { await mux.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)); }
        Assert.AreEqual(ConnectionState.Ended, (await changes()).Connection);
        await peer.ExpectEnd();
    }

    [TestMethod]
    public async Task RootTabsProjectNegotiatedActionsAndSeparateStableIdentities()
    {
        using var peer = new Peer();
        var opening = peer.Open();
        await peer.Hello(run: true, kill: true, machines: true);
        await peer.ListMachines(Peer.Machine());
        await peer.Reply((await peer.Request("events.subscribe")).Id, new {
            channel = 9, seq = 80, terminals = new[] { Peer.Owned("t1"), Peer.Owned("studio/t1") }
        });
        await using var session = await opening;
        IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var snapshot = mux.CurrentSnapshot;
        Assert.AreEqual(new MultiplexerCapabilities(true, true, true), snapshot.Capabilities);
        var local = snapshot.Machines.First();
        Assert.AreEqual(System.Net.Dns.GetHostName(), local.DisplayName);
        Assert.IsTrue(local.IsLocal);
        var machine = snapshot.Machines.Last();
        Assert.AreEqual(new MachineId(Peer.Studio), machine.Id);
        Assert.AreEqual(MachineState.Connected, machine.State);
        Assert.AreEqual("connected", machine.StatusLabel);
        Assert.IsNull(machine.OfflineGuidance);
        var space = machine.Spaces.Single();
        Assert.AreNotEqual(local.Spaces.Single().Id, space.Id);
        var tab = space.Tabs.Single();
        Assert.AreEqual("fixture", tab.Title);
        Assert.AreEqual("studio/t1 · fixture", tab.AccessibleLabel);
        var pane = Assert.IsInstanceOfType<PaneNode>(tab.Layout);
        Assert.AreEqual(2, snapshot.Sessions.Count);
        Assert.AreEqual("studio/t1", snapshot.Sessions[pane.SessionId].DisplayLocator);
        Assert.IsFalse(snapshot.Sessions.Keys.Any(id => id.Value == tab.Id.Value));
    }

    [TestMethod]
    public async Task RenamesKeepIdsAndDropsRemovePlacementsUntilReconnected()
    {
        using var peer = new Peer();
        await using var session = await peer.OpenSnapshot([Peer.Owned("studio/t2")], docs: false, remote: true);
        var mux = new HerdrCoreMultiplexer(session);
        var original = mux.CurrentSnapshot;
        Assert.AreEqual(default, original.Capabilities);
        var placed = original.FindPlacement(original.Sessions.Keys.Single())!;
        var revisions = new List<long> { original.Revision };
        mux.SnapshotChanged += () => revisions.Add(mux.CurrentSnapshot.Revision);

        await peer.PollRemote(Peer.Studio, "lab");
        var renamed = mux.CurrentSnapshot.FindPlacement(placed.Session.Id)!;
        Assert.AreEqual(placed.Tab.Id, renamed.Tab.Id);
        Assert.AreEqual(placed.Space.Id, renamed.Space.Id);
        Assert.AreEqual("lab/t2", renamed.Session.DisplayLocator);
        Assert.AreEqual("studio/t2", placed.Session.DisplayLocator);
        await Offline("connecting", MachineState.Connecting, "connecting", "Connecting to lab… Check progress with hc machine ls.");
        await Offline("needs_login", MachineState.NeedsAttention, "needs login", "lab needs login. Run hc machine login lab.");
        await Offline("needs_update", MachineState.NeedsAttention, "needs update", "lab needs an update. Update herdr-core on lab.");
        await Offline("unreachable", MachineState.Unavailable, "unreachable", "lab is unreachable. Check your connection and run hc machine ls.");
        await Offline("unknown", MachineState.Unavailable, "unavailable", "lab is unavailable. Check its status with hc machine ls.");
        await peer.PollRemote(Peer.Studio, "lab");
        Assert.AreEqual(placed.Tab.Id, mux.CurrentSnapshot.FindPlacement(placed.Session.Id)!.Tab.Id);
        Assert.AreEqual(8, revisions.Count);
        Assert.IsTrue(revisions.Zip(revisions.Skip(1)).All(pair => pair.First < pair.Second));

        async Task Offline(string state, MachineState expected, string label, string guidance)
        {
            await peer.PollRemote(Peer.Studio, "lab", state);
            var snapshot = mux.CurrentSnapshot;
            var machine = snapshot.FindMachine(placed.Machine.Id)!;
            Assert.AreEqual(expected, machine.State);
            Assert.AreEqual(label, machine.StatusLabel);
            Assert.AreEqual(guidance, machine.OfflineGuidance);
            Assert.IsEmpty(machine.Spaces);
            Assert.IsEmpty(snapshot.Sessions);
            Assert.IsEmpty(snapshot.DisownedSessions);
        }
    }

    [TestMethod]
    public async Task OnlyTheUnlabelledRootIsDisownedAndTheNextWatchDoesNotRepeatIt()
    {
        using var peer = new Peer();
        await using var mux = await peer.OpenMultiplexer([Unread(), Peer.Owned("t2"), Peer.Owned("t3"), Peer.Target("t4")]);
        var pane = await peer.Attach(mux, address: "t1");
        var lost = mux.SessionId("t2");
        var card = mux.SessionId("t3");
        await peer.Missed(81, Unread(), Peer.Target("t2"), AttachmentPeer.Child("t3", "t1"), Peer.Target("t4"));
        var change = mux.CurrentSnapshot;
        Assert.AreEqual(lost, change.DisownedSessions.Single());
        Assert.IsTrue(change.IsDisowned(lost));
        Assert.IsNotNull(change.FindBackstage(card));
        Assert.IsFalse(change.IsDisowned(card));
        var changes = mux.Observe();
        mux.Watch(mux.SessionId("t1"));
        var watched = await changes();
        Assert.AreEqual(Status.Idle, watched.Agents.Single().Status);
        Assert.IsEmpty(watched.DisownedSessions);
        await peer.Detach(pane, 4);
    }

    [TestMethod]
    public async Task MalformedTrailingEventStillPublishesAndReleasesTheEarlierCaptureBeforeEnded()
    {
        using var peer = new Peer();
        await using var mux = await peer.OpenMultiplexer([Peer.Owned()]);
        var cursor = mux.OpenCursor();
        var session = mux.SessionId();
        var changes = mux.Observe();
        await peer.Write(9, 0, [.. Event(81, "finished", null), .. "{\n"u8]);
        Assert.AreEqual(ConnectionState.Connected, (await changes()).Connection);
        Assert.AreEqual(ConnectionState.Ended, (await changes()).Connection);
        await mux.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.IsTrue(cursor.TryAdvance(out var removal));
        Assert.IsNull(removal.FindSession(session));
        Assert.IsEmpty(removal.DisownedSessions);
        Assert.IsTrue(cursor.TryAdvance(out var ended));
        Assert.AreEqual(ConnectionState.Ended, ended.Connection);
        Assert.IsFalse(cursor.TryAdvance(out _));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task OneFramePreservesAMoveOrDisownmentBeforeTheFollowingExit(bool move)
    {
        using var peer = new Peer();
        await using var mux = await peer.OpenMultiplexer([Peer.Owned(), Peer.Target("t9")]);
        var cursor = mux.OpenCursor();
        var session = mux.SessionId();
        var tab = cursor.Current.FindPlacement(session)!.Tab;
        Assert.IsEmpty(cursor.Current.DisownedSessions);
        var labels = new Dictionary<string, string>();
        if (move) labels["porchlight.space"] = "second";
        byte[] frame = [.. Event(81, "labels", new { labels }), .. Event(82, "finished", null)];
        await peer.Write(9, 0, frame);
        await peer.Credit(9, frame.Length);
        Assert.IsTrue(cursor.TryAdvance(out var change));
        if (move)
        {
            Assert.AreEqual(new SpaceId("peer/second"), change.FindTab(tab.Id)?.SpaceId);
            Assert.IsEmpty(change.DisownedSessions);
        }
        else
        {
            Assert.AreEqual(session, change.DisownedSessions.Single());
            Assert.IsNull(change.FindSession(session));
        }
        Assert.IsTrue(cursor.TryAdvance(out var exit));
        Assert.AreEqual(change.Revision + 1, exit.Revision);
        Assert.IsNull(exit.FindTab(tab.Id));
        Assert.IsEmpty(exit.DisownedSessions);
        Assert.AreSame(exit, mux.CurrentSnapshot);
        Assert.IsFalse(cursor.TryAdvance(out _));
    }

    static byte[] Event(int seq, string type, object? data) => [.. System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
        new { method = "event", @params = new { seq, type, terminal = Peer.Address, data } }), 10];

    [TestMethod]
    public async Task EventsBeatingTheSubscribeReplyStillFollowItsBaselineInOrder()
    {
        using var peer = new Peer();
        await using var mux = OpenPeer(peer);
        var cursor = mux.OpenCursor();
        await peer.Hello();
        await peer.Call("events.subscribe");
        byte[] frame = [.. Event(81, "labels", new { labels = new { } }), .. Event(82, "finished", null)];
        await peer.Write(9, 0, frame);
        await peer.Subscribe();
        await peer.Credit(9, frame.Length);
        await peer.Fence();
        Assert.IsTrue(cursor.TryAdvance(out var baseline));
        var placed = baseline.Sessions.Keys.Single();
        Assert.IsTrue(cursor.TryAdvance(out var disowned));
        Assert.IsTrue(disowned.IsDisowned(placed));
        Assert.IsTrue(cursor.TryAdvance(out var exited));
        Assert.IsEmpty(exited.DisownedSessions);
        Assert.AreSame(mux.CurrentSnapshot, exited);
    }

    [TestMethod]
    public async Task LayoutOrderAndSafeStickyWarningsSurviveCatalogUpdates()
    {
        using var peer = new Peer();
        await using var session = await peer.OpenSnapshot([Peer.Target("t1"), Peer.Target("t2")], docs: true, save: true);
        var mux = new HerdrCoreMultiplexer(session);
        Assert.IsEmpty(mux.CurrentSnapshot.Sessions);
        await peer.ReplyLayout(Peer.Space("z", "/Zed", "t2", "t1"), Peer.Space("a", "/Alpha"));
        await peer.Fence();
        var spaces = mux.CurrentSnapshot.Machines.Single().Spaces;
        Assert.AreEqual("Zed", spaces[0].DisplayName);
        Assert.AreEqual("Alpha", spaces[1].DisplayName);
        Assert.IsEmpty(spaces[1].Tabs);
        Assert.AreEqual("t2 · fixture", spaces[0].Tabs[0].AccessibleLabel);
        Assert.AreEqual("t1 · fixture", spaces[0].Tabs[1].AccessibleLabel);
        await peer.Reply(await peer.ChangedDocument(81), new { version = 2, value = new { schema = 77 } });
        await peer.Fence();
        var warning = $"{System.Net.Dns.GetHostName()}: space layout uses an unsupported version. Update Porchlight to save changes.";
        Assert.AreEqual(warning, mux.CurrentSnapshot.DiagnosticWarning);
        await peer.TerminalEvent(82, "t1", "finished", null);
        Assert.AreEqual(warning, mux.CurrentSnapshot.DiagnosticWarning);
        await peer.Reply(await peer.ChangedDocument(83), Peer.Layout(Peer.Space("z", "/Zed", "t2")));
        await peer.Fence();
        Assert.IsNull(mux.CurrentSnapshot.DiagnosticWarning);
    }

    [TestMethod]
    public async Task CrossMachineChildrenInheritOnlySurvivingOriginAndParentLinks()
    {
        using var peer = new Peer();
        await using var session = await peer.OpenSnapshot([
            Peer.Owned("t1"),
            new { address = "studio/t1", state = "live", parent = "t1", cwd = "/child", name = "Child" },
            new { address = "t3", state = "live", parent = "studio/t1", name = "Grandchild" }
        ], docs: false, remote: true);
        var mux = new HerdrCoreMultiplexer(session);
        var initial = mux.CurrentSnapshot;
        var root = initial.Machines[0].Spaces.Single();
        var origin = ((PaneNode)root.Tabs.Single().Layout).SessionId;
        var child = initial.Backstage[0];
        var grandchild = initial.Backstage[1];
        Assert.AreEqual(new BackstageEntry(child.SessionId, root.MachineId, root.Id, origin), child);
        Assert.AreEqual(child.SessionId, grandchild.ParentSessionId);
        Assert.AreEqual(origin, grandchild.OriginPaneSessionId);
        var remote = initial.Sessions[child.SessionId];
        Assert.AreEqual(new MachineId(Peer.Studio), remote.ExecutionMachineId);
        Assert.AreEqual("Child", remote.Title);
        Assert.AreEqual("/child", remote.Folder);
        Assert.AreEqual("studio/t1", remote.DisplayLocator);
        await peer.TerminalEvent(81, "studio/t1", "finished", null);
        var survivor = mux.CurrentSnapshot.Backstage.Single();
        Assert.AreEqual(grandchild with { ParentSessionId = null }, survivor);
        await peer.TerminalEvent(82, "t1", "finished", null);
        Assert.AreEqual(new BackstageEntry(grandchild.SessionId, root.MachineId), mux.CurrentSnapshot.Backstage.Single());
    }

    [TestMethod]
    public async Task StatusAndTurnTimerPublishOneCoherentRosterWithTheLatestTitles()
    {
        using var peer = new Peer();
        await using var session = await peer.OpenSnapshot([Peer.Owned("t1"),
            new { address = "t2", state = "live", labels = Peer.Labels, cwd = "/Code", title = "Task",
                status = new { app = "pi", state = "blocked", kind = "question" } }
        ], docs: false);
        var mux = new HerdrCoreMultiplexer(session);
        var before = mux.CurrentSnapshot;
        var agent = before.Agents.Single();
        Assert.AreEqual(new AgentSnapshot(agent.SessionId, new("Pi", "pi"), Status.NeedsInput, Multiplexer.InputRequest.Question), agent);
        var terminal = before.Sessions[agent.SessionId];
        Assert.AreEqual(agent.Program, terminal.Program);
        Assert.AreEqual("/Code", terminal.Folder);
        Assert.AreEqual("Task", terminal.Title);
        await peer.TerminalEvent(81, "t2", "status", new { status = new { app = "pi", state = "working" } });
        await peer.TerminalEvent(82, "t2", "title", new { title = "New task" });
        await peer.TerminalEvent(83, "t2", "status", new { status = new { app = "pi", state = "idle" } });
        var pending = mux.CurrentSnapshot;
        Assert.AreEqual(Status.Working, pending.Agents.Single().Status);
        MultiplexerSnapshot? notified = null;
        mux.SnapshotChanged += () => notified = mux.CurrentSnapshot;
        peer.Clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.IsNotNull(notified);
        Assert.IsTrue(notified.Revision > pending.Revision);
        var done = notified.Agents.Single();
        Assert.AreEqual(Status.Done, done.Status);
        Assert.IsTrue(done.NeedsAttention);
        Assert.IsNull(done.RequestedInput);
        Assert.AreEqual("New task", notified.FindPlacement(done.SessionId)!.Tab.Title);
        Assert.AreEqual("New task", notified.Sessions[done.SessionId].Title);
        await peer.TerminalEvent(84, "t2", "finished", null);
        Assert.IsEmpty(mux.CurrentSnapshot.Agents);
        Assert.IsNull(mux.CurrentSnapshot.FindSession(done.SessionId));
    }

    [TestMethod]
    public async Task WatchUnwatchCoverAndDetachPublishEvenWithoutAnotherCatalogFrame()
    {
        using var peer = new Peer();
        await using var mux = await peer.OpenMultiplexer([Unread(), AttachmentPeer.Child("t2", "t1")]);
        var pane = await peer.Attach(mux, address: "t1");
        var initial = mux.CurrentSnapshot;
        var target = initial.Agents.Single().SessionId;
        Assert.AreEqual(Status.Done, initial.Agents.Single().Status);
        var changes = mux.Observe();
        mux.Watch(target);
        var watched = await changes();
        mux.Watch(target); // A repaint watching the same pane cannot invalidate itself.
        mux.Watch(null);
        var unwatched = await changes();
        mux.Watch(target);
        var restored = await changes();
        var card = await peer.Attach(mux, address: "t2", channel: 7);
        var covered = await changes();
        await peer.Detach(card, 7);
        mux.Watch(target);
        var uncovered = await changes();
        await peer.Detach(pane, 4);
        var detached = await changes();
        CollectionAssert.AreEqual(new[] { Status.Idle, Status.Done, Status.Idle, Status.Done, Status.Idle, Status.Done },
            new[] { watched, unwatched, restored, covered, uncovered, detached }.Select(s => s.Agents.Single().Status).ToArray());
        Assert.AreEqual(Status.Done, initial.Agents.Single().Status);
    }

    [TestMethod]
    public async Task RemoteRenamePreservesOpaqueKeysAndTheEarlierSnapshot()
    {
        using var peer = new Peer();
        await using var session = await peer.OpenSnapshot([
            Peer.Target("studio/t1", new Dictionary<string, string> { ["porchlight.space"] = "work/plan" }),
            new { address = "t2", state = "live", parent = "studio/t1" }
        ], docs: false, remote: true);
        var mux = new HerdrCoreMultiplexer(session);
        var snapshot = mux.CurrentSnapshot;
        var remote = snapshot.Machines.Last();
        var space = remote.Spaces.Single();
        var tab = space.Tabs.Single();
        var pane = (PaneNode)tab.Layout;
        Assert.AreEqual("core-studio/work/plan", space.Id.Value);
        Assert.AreEqual("tab/core-studio/t1", tab.Id.Value);
        Assert.AreEqual("session/core-studio/t1", pane.SessionId.Value);
        await peer.PollRemote(Peer.Studio, "lab");
        Assert.AreEqual("studio", remote.DisplayName);
        var next = mux.CurrentSnapshot;
        Assert.AreEqual("lab", next.FindMachine(remote.Id)!.DisplayName);
        Assert.AreEqual(tab.Id, next.FindPlacement(pane.SessionId)!.Tab.Id);
        Assert.AreEqual(snapshot.Backstage.Single().SessionId, next.Backstage.Single().SessionId);
    }

    [TestMethod]
    public async Task InvalidProjectionOnTurnSettleDisconnectsWithASafeDiagnostic()
    {
        using var peer = new Peer();
        await using var session = await peer.OpenSnapshot([
            new { address = "t1", state = "live", labels = Peer.Labels, status = new { app = "pi", state = "working" } },
            new { address = "t2", state = "live", parent = "t1", name = "private title" }
        ], docs: false, run: true);
        var mux = new HerdrCoreMultiplexer(session);
        await peer.TerminalEvent(81, "t1", "status", new { status = new { app = "pi", state = "idle" } });
        var launch = mux.CreateTabAsync(new("peer/work"));
        await peer.Reply((await peer.Request("terminal.run")).Id, new { address = "t3" });
        await peer.Fence();
        DuplicateChild(session);
        peer.Clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.AreEqual(new CreateResult.Disconnected(), await launch.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        var end = await session.GatewayEnded.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.AreEqual(EndKind.Disconnected, end.Kind);
        Assert.AreEqual("Invalid herdr-core catalog. Reconnect to refresh the terminal list.", end.Message);
        Assert.AreEqual(end.Message, mux.CurrentSnapshot.Status);
        Assert.IsEmpty(mux.CurrentSnapshot.Machines);
        await peer.ExpectEnd();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GatewayEndAlwaysFollowsTerminalPublication(bool graceful)
    {
        using var peer = new Peer();
        await using var session = await peer.Connect();
        var mux = new HerdrCoreMultiplexer(session);
        Assert.IsNotEmpty(mux.CurrentSnapshot.Sessions);
        bool notifiedBeforeEnd = false;
        mux.SnapshotChanged += () => notifiedBeforeEnd = !session.GatewayEnded.IsCompleted &&
            mux.CurrentSnapshot.Connection == ConnectionState.Ended && mux.CurrentSnapshot.Machines.IsEmpty;
        if (graceful) await session.DisposeAsync();
        else peer.Dispose();
        var end = await session.GatewayEnded.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.IsTrue(notifiedBeforeEnd);
        Assert.AreEqual(end.Message, mux.CurrentSnapshot.Status);
    }

    [TestMethod]
    public async Task ClosingTheWindowUnwatchesBeforeWaitingForTheLastDetach()
    {
        using var peer = new Peer();
        await using var mux = await peer.OpenMultiplexer([Unread()]);
        var target = mux.SessionId("t1");
        await peer.Attach(mux, address: "t1");
        var changes = mux.Observe();
        mux.Watch(target);
        var watched = await changes();
        var closing = mux.DisposeAsync();
        await peer.Expect(4, 2);
        var detaching = await changes();
        await peer.Write(4, 2, []);
        await closing;
        Assert.AreEqual(Status.Idle, watched.Agents.Single().Status);
        Assert.AreEqual(Status.Done, detaching.Agents.Single().Status);
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
    }

    static object Unread() => new {
        address = "t1", state = "live", status = new { app = "pi", state = "idle" }, turn = 1,
        labels = new Dictionary<string, string> { ["porchlight.space"] = "work", ["porchlight.seen"] = "0" }
    };

    [TestMethod]
    public async Task DelayedReaderSignalCannotRollBackANewerWatchOrLoseItsUpdatedTitle()
    {
        using var peer = new Peer();
        await using var mux = await peer.OpenMultiplexer([Unread()]);
        var target = mux.SessionId("t1");
        await peer.Attach(mux, address: "t1");
        var cursor = mux.OpenCursor();
        var entered = new TaskCompletionSource<MultiplexerSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(4);
        mux.SnapshotChanged += () => {
            if (entered.TrySetResult(mux.CurrentSnapshot)) resume.Wait(timeout);
        };
        var bytes = await peer.WriteTerminalEvent(81, "t1", "title", new { title = "Updated" });
        MultiplexerSnapshot first;
        MultiplexerSnapshot watched;
        try
        {
            first = await entered.Task.WaitAsync(timeout);
            var changes = mux.Observe();
            mux.Watch(target);
            watched = await changes();
            Assert.IsTrue(cursor.TryAdvance(out var update));
            Assert.AreSame(first, update);
            Assert.IsTrue(cursor.TryAdvance(out update));
            Assert.AreSame(watched, update);
            Assert.AreSame(update, mux.OpenCursor().Current);
            Assert.IsFalse(cursor.TryAdvance(out _));
        }
        finally { resume.Set(); }
        await peer.Credit(9, bytes);
        var afterReader = mux.CurrentSnapshot;
        var lost = mux.Observe();
        await peer.Write(4, 2, "{\"reason\":\"holder_lost\"}"u8.ToArray());
        await lost();
        Assert.AreEqual(Status.Done, first.Agents.Single().Status);
        Assert.IsTrue(first.Revision < watched.Revision);
        Assert.AreEqual(Status.Idle, watched.Agents.Single().Status);
        Assert.AreEqual("Updated", watched.Sessions.Values.Single().Title);
        Assert.AreSame(watched, afterReader);
        Assert.AreEqual(Status.Done, mux.CurrentSnapshot.Agents.Single().Status);
        Assert.IsTrue(mux.CurrentSnapshot.Revision > afterReader.Revision);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InvalidProjectionDuringReaderOrShutdownUnwatchIsNotAnOrdinaryDetach(bool shutdown)
    {
        using var peer = new Peer();
        await using var session = await peer.OpenSnapshot([Unread(),
            new { address = "t2", state = "live", parent = "t1" }], docs: false);
        var mux = new HerdrCoreMultiplexer(session);
        var target = mux.SessionId("t1");
        await peer.Attach(mux, address: "t1");
        var changes = mux.Observe();
        mux.Watch(target);
        await changes();
        DuplicateChild(session);
        if (shutdown)
        {
            var closing = session.DisposeAsync();
            peer.Clock.Advance(TimeSpan.FromSeconds(3));
            await closing.AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        }
        else await peer.Write(4, 2, "{\"reason\":\"holder_lost\"}"u8.ToArray());
        var end = await session.GatewayEnded.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.AreEqual(EndKind.Disconnected, end.Kind);
        Assert.AreEqual("Invalid herdr-core catalog. Reconnect to refresh the terminal list.", end.Message);
        Assert.AreEqual(end.Message, mux.CurrentSnapshot.Status);
    }

    static HerdrCoreMultiplexer OpenPeer(Peer peer) => HerdrCoreMultiplexer.Open(new(Pipe: peer.PipePath),
        new LaunchIo(_ => null, _ => null, (_, _, ct) => peer.OpenStreamAsync(ct)!,
            (_, _, _) => throw new InvalidOperationException()), peer.Clock);

    // Core normally deduplicates wire records. Inject a duplicate at its output boundary
    // to exercise the adapter's validation barrier, not a protocol parser rejection.
    static void DuplicateChild(CoreSession session)
    {
        var child = session.Directory.Backstage.Single();
        session.Directory.Backstage = [child, child];
    }

    [TestMethod]
    public async Task LaunchWaitsForAPlacementSignalEvenWithConcurrentWatchPublication()
    {
        using var peer = new Peer();
        var session = await peer.OpenSnapshot([Unread()], docs: false, run: true);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var pane = await peer.Attach(mux, address: "t1");
        var launch = mux.CreateTabAsync(new("peer/work"));
        await peer.Reply((await peer.Request("terminal.run")).Id, new { address = "t2" });
        await peer.Fence();
        using var release = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(4);
        var placement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWatch = new ManualResetEventSlim();
        var watch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool signaled = false;
        mux.SnapshotChanged += () => {
            var live = mux.CurrentSnapshot;
            if (live.FindTab(new("tab/peer/t2")) == null) return;
            bool watched = live.Agents.Single().Status == Status.Idle;
            (watched ? watch : placement).TrySetResult();
            (watched ? releaseWatch : release).Wait(timeout + timeout);
            Volatile.Write(ref signaled, true);
        };
        var arrival = peer.TerminalEvent(81, "t2", "created", Peer.Owned("t2"));
        try
        {
            await placement.Task.WaitAsync(timeout);
            mux.Watch(mux.SessionId("t1"));
            await watch.Task.WaitAsync(timeout);
            Assert.IsFalse(launch.IsCompleted);
            // Either publisher can signal this placement. The reader is still in its callback.
            releaseWatch.Set();
            Assert.AreEqual(new CreateResult.Created(new("peer/work"), new("tab/peer/t2")), await launch.WaitAsync(timeout));
            Assert.IsTrue(Volatile.Read(ref signaled));
        }
        finally
        {
            releaseWatch.Set();
            release.Set();
            await arrival;
            await peer.Detach(pane, 4);
        }
    }

    [TestMethod]
    public async Task CompetingPublishersRetainEveryWatchTransitionAndTheLastReaderUpdate()
    {
        using var peer = new Peer();
        object[] roots = [Unread(), .. Enumerable.Range(2, 128).Select(n => Peer.Owned($"t{n}"))];
        await using var mux = await peer.OpenMultiplexer(roots);
        var target = mux.SessionId("t1");
        var sessionPane = await peer.Attach(mux, address: "t1");
        var cursor = mux.OpenCursor();
        var initial = cursor.Current.Revision;
        const int pairs = 20;
        var changes = mux.Observe();
        // No waiting for any publisher between changes. A pull can skip intermediate rows,
        // but each reversal must have a revision and signal, even if its worker runs late.
        for (int i = 0; i < pairs; i++)
        {
            mux.Watch(target);
            mux.Watch(null);
        }
        await peer.TerminalEvent(81, "t1", "title", new { title = "After watches" });
        for (int i = 0; i < pairs * 2 + 1; i++) await changes();
        var final = mux.CurrentSnapshot;
        await peer.Detach(sessionPane, 4);
        Assert.AreEqual(initial + pairs * 2 + 1, final.Revision);
        for (int i = 1; i <= pairs * 2; i++)
        {
            Assert.IsTrue(cursor.TryAdvance(out var update));
            Assert.AreEqual(initial + i, update.Revision);
            Assert.AreEqual(i % 2 == 1 ? Status.Idle : Status.Done, update.Agents.Single().Status);
        }
        Assert.IsTrue(cursor.TryAdvance(out var last));
        Assert.AreSame(final, last);
        var agent = final.Agents.Single();
        Assert.AreEqual(Status.Done, agent.Status);
        Assert.AreEqual("After watches", final.Sessions[agent.SessionId].Title);
    }

    [TestMethod]
    public async Task TeardownWaitsForEmptySignalWhileWatchWorkersAreDraining()
    {
        using var peer = new Peer();
        // Keep live projections in flight when the pipe closes.
        object[] roots = [Unread(), .. Enumerable.Range(2, 2000).Select(n => Peer.Owned($"t{n}"))];
        await using var session = await peer.OpenSnapshot(roots, docs: false);
        var mux = new HerdrCoreMultiplexer(session);
        var target = mux.SessionId("t1");
        await peer.Attach(mux, address: "t1");
        var cursor = mux.OpenCursor();
        bool emptySignalFinished = false;
        mux.SnapshotChanged += () => {
            if (mux.CurrentSnapshot.Connection != ConnectionState.Ended) return;
            // Widen the gap between the empty swap and completion of its notification.
            if (!session.GatewayEnded.Wait(TimeSpan.FromMilliseconds(100)))
                Volatile.Write(ref emptySignalFinished, true);
        };
        for (int i = 0; i < 2; i++)
        {
            mux.Watch(target);
            mux.Watch(null);
        }
        mux.Watch(target);
        peer.Dispose();
        await session.GatewayEnded.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        Assert.IsTrue(Volatile.Read(ref emptySignalFinished), "GatewayEnded overtook the empty snapshot notification.");
        for (int i = 0; i < 5; i++)
        {
            long prior = cursor.Current.Revision;
            Assert.IsTrue(cursor.TryAdvance(out var update));
            Assert.AreEqual(prior + 1, update.Revision);
            Assert.AreEqual(i % 2 == 0 ? Status.Idle : Status.Done, update.Agents.Single().Status);
        }
        Assert.IsTrue(cursor.TryAdvance(out var ended));
        Assert.AreSame(mux.CurrentSnapshot, ended);
        await mux.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.IsFalse(cursor.TryAdvance(out _));
        Assert.AreSame(ended, mux.OpenCursor().Current);
    }

    [TestMethod]
    public async Task ASecondAdapterCannotReplaceTheLiveCatalogSubscriber()
    {
        using var peer = new Peer();
        await using var session = await peer.Connect();
        var mux = new HerdrCoreMultiplexer(session);
        Assert.Throws<InvalidOperationException>(() => new HerdrCoreMultiplexer(session));
        await peer.TerminalEvent(81, Peer.Address, "finished", null);
        Assert.IsEmpty(mux.CurrentSnapshot.Sessions);
    }
}
