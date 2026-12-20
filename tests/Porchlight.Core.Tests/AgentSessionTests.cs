using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.Core.Tests;

[TestClass]
public class AgentSessionTests
{
    static object Terminal(string address, string? state, string? app = "pi", ulong turn = 0, ulong? ms = null,
        string? kind = null, string? parent = null, object? labels = null) => new {
        address, state = "live", status = new { state, app, kind, msg = "private message", title = "private title" },
        turn, status_ms = ms, parent, labels = labels ?? Peer.Labels, cwd = "/Work", foreground = new { argv = new[] { "tig" } }, title = "✳ Public tab"
    };

    static async Task<CoreSession> Connect(Peer peer, object[] terminals, object[]? machines = null, bool actions = false)
    {
        var opening = peer.Open();
        await peer.Hello(machines: machines != null, kill: actions, run: actions, label: actions);
        if (machines != null) await peer.ListMachines(machines);
        await peer.Reply((await peer.Request("events.subscribe")).Id, new { channel = 9, seq = 0, terminals });
        return await opening;
    }

    static byte[] Line(string method, object args) => [.. JsonSerializer.SerializeToUtf8Bytes(new { method, @params = args }), 10];
    static byte[] Event(int seq, string type, object? data, string terminal = "t1") => Line("event", new { seq, type, terminal, data });
    static byte[] Status(int seq, string? state, string? kind = null, string terminal = "t1") => Event(seq, "status", new {
        status = state == null ? null : new { state, kind, app = "pi", msg = "private message", title = "private title" }, status_ms = seq
    }, terminal);
    static async Task Send(Peer p, params byte[][] lines)
    {
        var frame = lines.SelectMany(line => line).ToArray();
        await p.Write(9, 0, frame); await p.Credit(9, frame.Length);
    }

    [TestMethod]
    public async Task RefusedSeenWriteRefreshesTheRosterWithoutReplacingTheDirectory()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "idle", turn: 1, labels: Seen("0"))], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1"));
        int id = await Label(p, "t1", "1");
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        var directory = s.Directory;
        int changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);

        await p.Refuse(id); await p.Fence();
        Assert.AreEqual(1, changes);
        Assert.AreSame(directory, s.Directory);
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task OnlyEdgesNotifyAndFlapsCoalesceEvenInsideOneFrame()
    {
        using var peer = new Peer();
        await using var s = await Connect(peer, [Terminal("t1", "working"), Terminal("t2", "blocked", kind: "permission")]);
        Assert.IsEmpty(s.DrainNotifications());
        await Send(peer, Status(1, "blocked", "question"));
        var target = new TerminalRef("peer", "t1");
        Assert.AreEqual(new AgentNotification(target, NotificationKind.NeedsInput, InputRequest.Question,
            "Pi", "Local", "Work", "Public tab"), s.DrainNotifications().Single().Notification);
        await Send(peer, Status(2, "error", "permission"));
        Assert.IsEmpty(s.DrainNotifications());
        Assert.AreEqual(InputRequest.Permission, s.Agents[0].RequestedInput);
        await Send(peer, Status(3, "working"), Status(4, "blocked"), Status(5, "working"));
        Assert.AreEqual(new NotificationChange(target, null), s.DrainNotifications().Single());
        await Send(peer, Status(6, "blocked"), Status(7, "working"));
        Assert.AreEqual(new NotificationChange(target, null), s.DrainNotifications().Single());
        await Send(peer, Status(8, "error", "future"), Status(9, "idle"));
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
    }

    [TestMethod]
    public async Task CoalescedNoticesDrainInOrderOfTheirLatestEdge()
    {
        using var peer = new Peer();
        await using var s = await Connect(peer, [Terminal("t1", "idle"), Terminal("t2", "idle")]);
        await Send(peer, Status(1, "blocked"), Status(2, "blocked", terminal: "t2"), Status(3, "working"), Status(4, "blocked"));
        CollectionAssert.AreEqual(new[] { "t2", "t1" }, s.DrainNotifications().Select(c => c.Notification!.Target.LocalId).ToArray());
    }

    [TestMethod]
    public async Task ConfirmedPaneExitRetractsBeforeCompletionWithoutWaitingForCatalogRemoval()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working")]);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        await Send(p, Status(1, "blocked"));
        var alert = s.DrainNotifications().Single();
        Assert.AreEqual(NotificationKind.NeedsInput, alert.Notification!.Kind);
        var directory = s.Directory;
        int changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);

        await p.Write(4, 2, "{\"reason\":\"exited\",\"exit_code\":0}"u8.ToArray());
        Assert.AreEqual(AttachmentEndKind.Exited, (await pane.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
        Assert.AreEqual(new NotificationChange(alert.Target, null), s.DrainNotifications().Single());
        await p.Fence();
        Assert.AreEqual(1, changes);
        Assert.AreSame(directory, s.Directory);
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Event(2, "removed", null));
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod]
    public async Task WatchCancelsOnlyItsTargetAndRemembersWatchingAcrossTurnSettle()
    {
        using var peer = new Peer();
        await using var s = await Connect(peer, [Terminal("t1", "working"), Terminal("t2", "working")]);
        var t1 = new TerminalRef("peer", "t1");
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await peer.Attach(mux, address: "t1");
        await Send(peer, Status(1, "blocked"), Status(2, "blocked", terminal: "t2"));
        var events = 0; s.CatalogChanged += () => Interlocked.Increment(ref events);
        s.Watch(t1); s.Watch(t1);
        Assert.AreEqual(0, events);
        Assert.AreEqual("t2", s.DrainNotifications().Single().Target.LocalId);
        await peer.Detach(pane, 4);
        pane = await peer.Attach(mux, address: "t2");
        s.Watch(new("peer", "t2"));
        Assert.IsNull(s.DrainNotifications().Single().Notification); // already delivered
        s.Watch(null);
        await Send(peer, Status(3, "idle")); // blocked → idle, no turn event on this older core
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single(a => a.Target == t1).Status);
        await peer.Detach(pane, 4);
        pane = await peer.Attach(mux, address: "t1");
        var before = s.Agents; events = 0;
        s.Watch(t1);
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == t1).Status);
        Assert.AreEqual(AgentStatus.Done, before.Single(a => a.Target == t1).Status);
        Assert.IsEmpty(s.DrainNotifications()); Assert.AreEqual(0, events);
        await Send(peer, Status(4, "working"), Status(5, "idle"));
        s.Watch(null); await Send(peer, Turn(6, 1));
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == t1).Status);
        Assert.IsEmpty(s.DrainNotifications());
        await Send(peer, Status(7, "working"), Status(8, "done"), Turn(9, 2, "done"));
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await Send(peer, Event(10, "labels", new { labels = new Dictionary<string, string> { ["porchlight.space"] = "work", ["herdr.seen"] = "2" } }));
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single(a => a.Target == t1).Status);
        await Send(peer, Event(11, "labels", new { labels = Seen("2") }));
        Assert.IsNull(s.DrainNotifications().Single().Notification);
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == t1).Status);
        await peer.Fence(); // no unsupported label RPC
        await peer.Detach(pane, 4);
    }

    [TestMethod]
    public async Task WatchingAnUnavailableRootClearsThePreviouslyWatchedRoot()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal("t2", "working")]);
        await using var mux = new HerdrCoreMultiplexer(s);
        var first = await p.Attach(mux, address: "t1");
        var previous = new TerminalRef("peer", "t1");
        var next = new TerminalRef("peer", "t2");
        int seq = 0;
        async Task CheckUnwatched()
        {
            s.Watch(previous);
            s.Watch(next);
            await Send(p, Status(++seq, "blocked"));
            Assert.AreEqual(previous, s.DrainNotifications().Single().Notification!.Target);
            await Send(p, Status(++seq, "working"));
            Assert.IsNull(s.DrainNotifications().Single().Notification);
        }

        var second = mux.Attach(mux.SessionId("t2"), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        await CheckUnwatched(); // No grant yet.
        await p.Attached(id, 5, "t2"); Assert.IsTrue(await second.Ready);
        var closing = second.DisposeAsync(); Assert.IsEmpty(await p.Expect(5, 2));
        await CheckUnwatched(); // CLOSE is in flight.
        await p.Write(5, 2, []); await closing;
        await CheckUnwatched(); // No attachment.
        await p.Detach(first, 4);
    }

    [TestMethod]
    public async Task WarmWatchSurvivesOtherRootsClosingAndStopsUnderBackstage()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal("t2", "working"),
            Terminal("t3", "working"), Terminal("t4", "working", parent: "t1")], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var first = await p.Attach(mux, address: "t1");
        var second = await p.Attach(mux, address: "t2", channel: 5);
        var third = await p.Attach(mux, address: "t3", channel: 6);
        s.Watch(new("peer", "t1")); await p.Reply(await Label(p, "t1", "0"), new { });
        await p.Write(5, 0, [65]); await p.Credit(5, 1);
        await Send(p, Status(1, "blocked", terminal: "t2"), Status(2, "blocked", terminal: "t3"));
        CollectionAssert.AreEqual(new[] { "t2", "t3" }, s.DrainNotifications().Select(c => c.Target.LocalId).ToArray());
        s.Watch(new("peer", "t2")); await p.Reply(await Label(p, "t2", "0"), new { });
        Assert.AreEqual(new NotificationChange(new("peer", "t2"), null), s.DrainNotifications().Single());
        await p.Detach(third, 6);
        await Send(p, Status(3, "working", terminal: "t2"), Status(4, "blocked", terminal: "t2"));
        Assert.IsEmpty(s.DrainNotifications());

        var card = await p.Attach(mux, address: "t4", channel: 7);
        s.Watch(new("peer", "t1"));
        await Send(p, Status(5, "blocked"), Status(6, "working", terminal: "t2"), Status(7, "blocked", terminal: "t2"));
        CollectionAssert.AreEqual(new[] { "t1", "t2" }, s.DrainNotifications().Select(c => c.Target.LocalId).ToArray());
        await p.Detach(card, 7); await p.Detach(first, 4); await p.Detach(second, 5);
    }

    [TestMethod]
    public async Task AuxiliaryLoadingAndGrantPreventEitherPaneFromWatchingUntilUncovered()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal("t2", "working"),
            Terminal("t3", "working", parent: "t1")], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var workspace = await p.Attach(mux, address: "t1");
        var target = new TerminalRef("peer", "t1");
        s.Watch(target); await p.Reply(await Label(p, "t1", "0"), new { });
        var auxiliary = mux.Attach(mux.SessionId("t3"), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        s.Watch(target); // stale activation during loading
        await Send(p, Status(1, "done"), Turn(2, 1, "done"));
        Assert.AreEqual(target, s.DrainNotifications().Single().Notification!.Target);
        await p.Attached(id, 7, "t3"); Assert.IsTrue(await auxiliary.Ready);
        s.Watch(new("peer", "t2")); s.Watch(target);
        await Send(p, Status(3, "blocked", terminal: "t2"));
        Assert.AreEqual("t2", s.DrainNotifications().Single().Notification!.Target.LocalId);
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single(a => a.Target == target).Status);
        var closing = auxiliary.DisposeAsync(); Assert.IsEmpty(await p.Expect(7, 2));
        s.Watch(target); // Dismissal uncovers the workspace before the peer acknowledges CLOSE.
        await p.Reply(await Label(p, "t1", "1"), new { });
        await p.Write(7, 2, []); await closing;
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == target).Status);
        await p.Detach(workspace, 4);
    }

    static async Task<int> Label(Peer p, string route, string turn)
    {
        var (id, args) = await p.Request("terminal.label");
        Assert.AreEqual(1, id % 2);
        Assert.AreEqual(route, args.GetProperty("terminal").GetString());
        Assert.AreEqual(2, args.EnumerateObject().Count());
        Assert.AreEqual(1, args.GetProperty("labels").EnumerateObject().Count());
        Assert.AreEqual(turn, args.GetProperty("labels").GetProperty("porchlight.seen").GetString());
        return id;
    }

    [TestMethod]
    public async Task RemoteBackstageIsUnsupervisedAndStaysAttachedWhenItsLocalOriginExits()
    {
        using var p = new Peer();
        const string child = "studio/t74";
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal(child, "working", parent: "t1")],
            machines: [Peer.Machine()], actions: true);
        var target = s.Agents.Single().Backstage.Single().Target;
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = mux.Attach(mux.SessionId(child), new(24, 80), new TestOutput());
        var (request, args) = await p.Request("terminal.attach");
        Assert.AreEqual("core-studio/t74", args.GetProperty("terminal").GetString());
        await p.Attached(request, address: child);
        Assert.IsTrue(await lease.Ready);
        s.Watch(target);
        await Send(p, Status(1, "blocked", terminal: child), Event(2, "finished", null), Event(3, "removed", null));
        Assert.IsEmpty(s.Agents);
        Assert.IsEmpty(s.DrainNotifications());
        var survivor = s.Directory.Backstage.Single();
        Assert.IsNull(survivor.Space);
        Assert.IsTrue(survivor.Origin.IsLocal);
        Assert.AreEqual(target, survivor.Target);
        await p.Fence(); // No seen write or CLOSE.
        await p.Detach(lease, 4);
    }

    [TestMethod]
    public async Task LabelWritesArePinnedCoalescedAndIndependentOfKillAndRun()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", labels: Seen("malformed")),
            Terminal("studio/t1", "done", turn: 8, labels: Seen("7"))],
            machines: [Peer.Machine(id: "stable")], actions: true);
        var remote = new TerminalRef("stable", "t1");
        var local = new TerminalRef("peer", "t1");
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "studio/t1");
        s.Watch(new("stale", "t1")); s.Watch(remote);
        int remoteId = await Label(p, "stable/t1", "8");
        await p.Detach(pane, 4);
        pane = await p.Attach(mux, address: "t1");
        s.Watch(local);
        int localId = await Label(p, "t1", "0");
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == remote).Status);
        var kill = mux.CloseTabAsync(mux.CurrentSnapshot.FindPlacement(mux.SessionId("t1"))!.Tab.Id);
        int killId = (await p.Request("terminal.kill")).Id;
        var launch = mux.CreateSpaceAsync(mux.CurrentSnapshot.Machines[0].Id);
        int runId = (await p.Request("terminal.run")).Id;
        Assert.AreEqual(4, new[] { remoteId, localId, killId, runId }.Distinct().Count());
        await p.Refuse(runId); Assert.IsInstanceOfType<CreateResult.Failed>(await launch);
        await p.Reply(killId, new { }); Assert.AreEqual(new CloseResult.Accepted(), await kill);
        await Send(p, Turn(1, 1, "working"), Turn(2, 2, "working"));
        s.Watch(null); await p.Reply(localId, new { });
        int newest = await Label(p, "t1", "2");
        await p.Reply(newest, new { }); await p.Refuse(remoteId); await p.Fence();
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single(a => a.Target == remote).Status); // optimistic 8 rolled back
        await p.Detach(pane, 4);
        pane = await p.Attach(mux, address: "studio/t1");
        s.Watch(remote); s.Watch(remote); await p.Fence(); // refusal never spin-retries turn 8
        await Send(p, Event(3, "labels", new { labels = Seen("10") }, "studio/t1"));
        s.Watch(null); s.Watch(remote); await p.Fence(); // never lower 10 to 8
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == remote).Status);
        await p.Detach(pane, 4);
    }

    [TestMethod]
    [DataRow("cleared")]
    [DataRow("unknown")]
    [DataRow("finished")]
    [DataRow("lost")]
    [DataRow("removed")]
    public async Task LossOfReportingRetractsButNeverFinishesEvenWithAPendingTurn(string cause)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal("t2", "working")]);
        byte[] Lose(int seq, string address) => cause switch {
            "cleared" => Status(seq, null, terminal: address), "unknown" => Status(seq, "future", terminal: address),
            _ => Event(seq, cause, null, address)
        };
        await Send(p, Status(1, "blocked"), Status(2, "done", terminal: "t2"));
        Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
        await Send(p, Lose(3, "t1"), Lose(4, "t2"), Turn(5, 1));
        p.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsEmpty(s.Agents);
        Assert.AreEqual(new NotificationChange(new("peer", "t1"), null), s.DrainNotifications().Single());
    }

    [TestMethod, DataRow("restarted", false), DataRow("restarted", true), DataRow("created", true)]
    public async Task RemoteReplacementCancelsAPendingTurnEvenWithAnIdenticalReport(string arrival, bool held)
    {
        using var p = new Peer();
        const string address = "studio/t1";
        await using var s = await Connect(p, [Terminal(address, "working")], [Peer.Machine()]);
        await Send(p, Status(1, "idle", terminal: address));
        Assert.AreEqual(AgentStatus.Working, s.Agents.Single().Status);
        if (held)
        {
            await Send(p, Event(2, "removed", null, address));
            await p.Call("machine.list");
        }
        await Send(p, Event(3, arrival, Terminal(address, "idle", ms: 1), address));
        if (held) { await p.ReplyMachines(Peer.Machine()); await p.Fence(); }

        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        Assert.IsEmpty(s.DrainNotifications());
    }

    static async Task Rename(Peer p, bool eventsFirst, Func<Task> before, params byte[][] echoes)
    {
        // Dispatch a passive poll before starting any 250ms timers.
        if (!eventsFirst) { p.AdvancePoll(); await p.Call("machine.list"); }
        await before();
        if (eventsFirst) { await Send(p, echoes); await p.Call("machine.list"); }
        await p.ReplyMachines(Peer.Machine("office"));
        if (!eventsFirst) await Send(p, echoes);
        await p.Fence();
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(true, true)]
    public async Task RestartDuringRenameStillCancelsThePendingTurn(bool eventsFirst, bool followedByCreation)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("studio/t1", "working")], [Peer.Machine()]);
        var mirror = Terminal("office/t1", "idle");
        await Rename(p, eventsFirst, () => Send(p, Status(1, "idle", terminal: "studio/t1")),
            Event(2, "removed", null, "studio/t1"), Event(3, "restarted", mirror, "office/t1"),
            followedByCreation ? Event(4, "created", mirror, "office/t1") : []);

        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual("office/t1", s.Agents.Single().Terminal.Address);
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod, DataRow("studio/t1", false), DataRow("core-studio/t1", false), DataRow("studio/t1", true)]
    public async Task HeldRestartFollowsItsOwnerThroughAListingThatAlsoRenamesIt(string address, bool pollFirst)
    {
        using var p = new Peer();
        var child = Terminal("studio/t2", "working", parent: "studio/t1");
        await using var s = await Connect(p, [Terminal(address, "working"), child], [Peer.Machine()]);
        if (pollFirst) { p.AdvancePoll(); await p.Call("machine.list"); }
        await Send(p, Status(1, "idle", terminal: address), Event(2, "removed", null, address),
            Event(3, "restarted", Terminal(address, "idle", ms: 3), address),
            Event(4, "removed", null, "studio/t2"), Event(5, "restarted", child, "studio/t2"));
        if (pollFirst)
        {
            await p.ReplyMachines(Peer.Machine("office")); await p.Call("machine.list");
            p.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.IsEmpty(s.DrainNotifications());
            await p.ReplyMachines(Peer.Machine("office"));
        }
        else await p.ListMachines(Peer.Machine("office"));
        await p.Fence();
        await p.PollRemote(Peer.Studio, "office");

        var agent = s.Agents.Single();
        Assert.AreEqual("office/t1", agent.Terminal.Address);
        Assert.AreEqual(3UL, agent.StatusMs);
        Assert.AreEqual("office/t2", agent.Backstage.Single().Address);
        Assert.AreEqual(AgentStatus.Idle, agent.Status);
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod]
    public async Task HeldRestartRetractsUnreadDoneAndCanMarkTheSameTurnSeenAgain()
    {
        using var p = new Peer();
        const string address = "studio/t1";
        await using var s = await Connect(p, [Terminal(address, "working", turn: 8)], [Peer.Machine()], actions: true);
        var target = new TerminalRef(Peer.Studio, "t1");
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: address);
        s.Watch(target);
        await p.Reply(await Label(p, Peer.Studio + "/t1", "8"), new { });
        await p.Detach(pane, 4);
        await Send(p, Status(1, "idle", terminal: address));
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);

        await Send(p, Event(2, "removed", null, address), Event(3, "restarted", Terminal(address, "idle", turn: 8), address));
        await p.ListMachines(Peer.Machine()); await p.Fence();
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        Assert.AreEqual(new NotificationChange(target, null), s.DrainNotifications().Single());
        pane = await p.Attach(mux, address: address);
        s.Watch(target);
        await p.Reply(await Label(p, Peer.Studio + "/t1", "8"), new { });
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task OneListingPublishesHeldReplacementsRemovalAndRenameTogether()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("studio/t1", "working", turn: 5, labels: Seen("5")),
            Terminal("studio/t2", "working"), Terminal("desk/t1", "working"), Terminal("lab/t1", "working")],
            [Peer.Machine(), Peer.Machine("desk", "second"), Peer.Machine("lab", "third")]);
        await Send(p, Status(1, "idle", terminal: "studio/t1"), Status(2, "blocked", terminal: "studio/t2"),
            Status(3, "idle", terminal: "desk/t1"), Status(4, "idle", terminal: "lab/t1"));
        var prompt = s.DrainNotifications().Single();
        Assert.AreEqual(NotificationKind.NeedsInput, prompt.Notification!.Kind);

        await Send(p, Event(5, "removed", null, "studio/t1"), Event(6, "removed", null, "studio/t2"),
            Event(7, "restarted", Terminal("studio/t1", "working", turn: 6, labels: Seen("0")), "studio/t1"),
            Status(8, "idle", terminal: "studio/t1"), Event(9, "turn", new { turn = 5 }, "studio/t1"),
            Event(10, "labels", new { labels = Seen("5") }, "studio/t1"),
            // This creation is buffered as a possible swap, but desk keeps its alias.
            Event(11, "created", Terminal("desk/t1", "idle"), "desk/t1"),
            Event(12, "removed", null, "lab/t1"), Event(13, "created", Terminal("office/t1", "idle"), "office/t1"));
        Assert.AreEqual(4, s.Agents.Count);
        Assert.IsEmpty(s.DrainNotifications());
        var publications = new List<(MachineDirectory Directory, IReadOnlyList<Agent> Agents, IReadOnlyList<NotificationChange> Notices)>();
        s.CatalogChanged += () => publications.Add((s.Directory, s.Agents, s.DrainNotifications()));
        await p.ListMachines(Peer.Machine(), Peer.Machine("desk", "second"), Peer.Machine("office", "third"));
        await p.Fence();

        var (directory, agents, notices) = publications.Single();
        Assert.AreEqual(new NotificationChange(prompt.Target, null), notices.Single());
        Assert.AreEqual(3, directory.Terminals.Count);
        foreach (var agent in agents) Assert.AreSame(directory.Terminals.Single(t => t.Target == agent.Target), agent.Terminal);
        var studio = agents.Single(a => a.Terminal.Address == "studio/t1");
        Assert.AreEqual(8UL, studio.StatusMs);
        Assert.AreEqual(AgentStatus.Idle, studio.Status);
        Assert.AreEqual(AgentStatus.Idle, agents.Single(a => a.Terminal.Address == "desk/t1").Status);
        Assert.AreEqual(AgentStatus.Working, agents.Single(a => a.Terminal.Address == "office/t1").Status);
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(new TerminalRef("third", "t1"), publications[1].Notices.Single().Notification!.Target);
        Assert.AreEqual(2, publications.Count);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task RenameMirrorsResyncOnlyChangedReportsAndKeepStillActivePrompts(bool eventsFirst)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("studio/t1", "idle"), Terminal("studio/t2", "idle"),
            Terminal("t3", "working")], [Peer.Machine()]);
        await Rename(p, eventsFirst, async () => {
            await Send(p, Status(1, "blocked", terminal: "studio/t1"), Status(2, "blocked", terminal: "studio/t2"),
                Status(3, "idle", terminal: "t3"));
            Assert.AreEqual(2, s.DrainNotifications().Count);
        }, Event(4, "removed", null, "studio/t1"), Event(5, "removed", null, "studio/t2"),
            Event(6, "created", Terminal("office/t1", "working"), "office/t1"),
            Event(7, "created", Terminal("office/t2", "blocked", turn: 1), "office/t2"));
        Assert.AreEqual(new NotificationChange(new(Peer.Studio, "t1"), null), s.DrainNotifications().Single());
        Assert.AreEqual(AgentStatus.NeedsInput, s.Agents.Single(a => a.Terminal.Address == "office/t2").Status);
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(new TerminalRef("peer", "t3"), s.DrainNotifications().Single().Notification!.Target);
    }

    [TestMethod, DataRow("paired"), DataRow("split"), DataRow("interleaved")]
    public async Task SwappedAliasesApplyTheBufferedRestartOnlyToItsConfirmedOwner(string order)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("a/t1", "working"), Terminal("b/t1", "working")],
            [Peer.Machine("a", "left"), Peer.Machine("b", "right")]);
        await Send(p, Status(1, "idle", terminal: "a/t1"), Status(2, "idle", terminal: "b/t1"), Event(3, "removed", null, "a/t1"));
        await p.Call("machine.list");
        if (order != "interleaved") await Send(p, Event(4, "removed", null, "b/t1"));
        await Send(p, Event(5, "restarted", Terminal("b/t1", "working"), "b/t1"), Status(6, "idle", terminal: "b/t1"));
        if (order == "interleaved") await Send(p, Event(7, "removed", null, "b/t1"));
        var echo = Event(8, "created", Terminal("a/t1", "idle"), "a/t1");
        if (order != "split") await Send(p, echo);
        await p.ReplyMachines(Peer.Machine("b", "left"), Peer.Machine("a", "right"));
        if (order == "split") await Send(p, echo);
        await p.Fence();
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target.MachineId == "left").Status);
        Assert.AreEqual(AgentStatus.Working, s.Agents.Single(a => a.Target.MachineId == "right").Status);
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(new TerminalRef("right", "t1"), s.DrainNotifications().Single().Notification!.Target);
    }

    [TestMethod, DataRow("restarted", false), DataRow("created", false), DataRow("created", true)]
    public async Task ASlowListingSettlesOnlyTheTurnsThatSurviveConfirmation(string arrival, bool rename)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("studio/t1", "working"), Terminal("t2", "working")], [Peer.Machine()]);
        string address = rename ? "office/t1" : "studio/t1";
        await Send(p, Status(1, "idle", terminal: "studio/t1"), Status(2, "idle", terminal: "t2"),
            Event(3, "removed", null, "studio/t1"), Event(4, arrival, Terminal(address, "idle"), address));
        await p.Call("machine.list");
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(new TerminalRef("peer", "t2"), s.DrainNotifications().Single().Target);
        await p.ReplyMachines(Peer.Machine(rename ? "office" : "studio")); await p.Fence();
        var remote = s.Agents.Single(a => !a.Machine.IsLocal);
        Assert.AreEqual(rename ? AgentStatus.Done : AgentStatus.Idle, remote.Status);
        if (rename) Assert.AreEqual(remote.Target, s.DrainNotifications().Single().Notification!.Target);
        else Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod, DataRow("restarted"), DataRow("created")]
    public async Task ArrivalIntoAMissingSpellingHoldDefersThePendingTurn(string arrival)
    {
        using var p = new Peer();
        const string alias = "studio/t1", id = "core-studio/t1";
        await using var s = await Connect(p, [Terminal(alias, "working"), Terminal(id, "working")], [Peer.Machine()]);
        await p.Missed(2, Terminal(id, "working")); await p.Call("machine.list");
        await Send(p, Status(3, "idle", terminal: id), Event(4, arrival, Terminal(alias, "idle"), alias));
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsEmpty(s.DrainNotifications());
        Assert.AreEqual(AgentStatus.Working, s.Agents.Single().Status);

        await p.ReplyMachines(Peer.Machine()); await p.Fence();
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod, DataRow("studio/t1"), DataRow("core-studio/t1")]
    public async Task MissingSpellingCannotMaskTheOtherSpellingsRestart(string address)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("studio/t1", "idle"), Terminal("core-studio/t1", "idle")], [Peer.Machine()]);
        await Send(p, Status(1, "blocked", terminal: address));
        var prompt = s.DrainNotifications().Single();
        await p.Missed(2); await p.Call("machine.list");
        await Send(p, Event(3, "restarted", Terminal(address, "blocked"), address));
        await p.ReplyMachines(Peer.Machine()); await p.Fence();
        Assert.AreEqual(AgentStatus.NeedsInput, s.Agents.Single().Status);
        Assert.AreEqual(new NotificationChange(prompt.Target, null), s.DrainNotifications().Single());
    }

    [TestMethod]
    public async Task RestartWhileOfflineDoesNotRestoreThePreviousSessionsViewedTurn()
    {
        using var p = new Peer();
        const string address = "studio/t1";
        var target = new TerminalRef(Peer.Studio, "t1");
        var report = Terminal(address, "idle", turn: 8, labels: Seen("7"));
        await using var s = await Connect(p, [report], [Peer.Machine()]);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: address);
        s.Watch(target);
        await p.Detach(pane, 4);
        await p.PollRemote(Peer.Studio, "studio", "unreachable");
        await Send(p, Event(1, "removed", null, address), Event(2, "restarted", report, address));
        await p.ListMachines(Peer.Machine(state: "unreachable")); await p.Fence();
        await p.PollRemote(Peer.Studio, "studio");
        pane = await p.Attach(mux, address: address);
        s.Watch(target);
        var status = s.Agents.Single().Status;
        await p.Detach(pane, 4);
        Assert.AreEqual(AgentStatus.Idle, status);
    }

    [TestMethod, DataRow("studio/t2", AgentStatus.Idle), DataRow("desk/t1", AgentStatus.Working)]
    public async Task RestartDuringASiblingHoldCannotSwallowItsOwnRemoval(string sibling, AgentStatus beforeConfirmation)
    {
        using var p = new Peer();
        object[] machines = [Peer.Machine(), Peer.Machine("desk", "second")];
        await using var s = await Connect(p, [Terminal("studio/t1", "working"), Terminal(sibling, "idle")], machines);
        await Send(p, Event(1, "removed", null, sibling));
        await p.Call("machine.list");
        await Send(p, Event(2, "restarted", Terminal("studio/t1", "idle"), "studio/t1"));
        Assert.AreEqual(beforeConfirmation, s.Agents.Single(a => a.Terminal.Address == "studio/t1").Status);
        await Send(p, Event(3, "removed", null, "studio/t1"));
        await p.ReplyMachines(machines);
        await p.ListMachines(machines); await p.Fence();
        Assert.IsEmpty(s.Directory.Terminals);
        Assert.IsEmpty(s.Agents);
    }

    [TestMethod, DataRow("status", AgentStatus.NeedsInput), DataRow("turn", AgentStatus.Done), DataRow("labels", AgentStatus.Done)]
    public async Task MovedRestartAppliesUpdatesToTheNewestMirror(string update, AgentStatus expected)
    {
        using var p = new Peer();
        const string oldAddress = "studio/t1", destination = "office/t1";
        await using var s = await Connect(p, [Terminal(oldAddress, "idle")], [Peer.Machine()]);
        p.AdvancePoll(); await p.Call("machine.list");
        await Send(p, Event(2, "removed", null, oldAddress),
            Event(3, "restarted", Terminal(oldAddress, "idle"), oldAddress),
            Event(4, "created", Terminal(destination, "idle", turn: 5, ms: 4, labels: Seen("5")), destination));
        await p.ReplyMachines(Peer.Machine("office")); await p.Call("machine.list");
        Assert.IsNull(s.Agents.Single().StatusMs); // The newer mirror is still provisional.
        await Send(p, update switch {
            "status" => Status(5, "blocked", terminal: destination),
            "turn" => Event(5, "turn", new { turn = 6 }, destination),
            _ => Event(5, "labels", new { labels = Seen("4") }, destination)
        });
        await p.ReplyMachines(Peer.Machine("office")); await p.Fence();
        var agent = s.Agents.Single();
        Assert.AreEqual(expected, agent.Status);
        Assert.AreEqual(update == "status" ? 5UL : 4UL, agent.StatusMs);
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task RenameDoesNotSettleOrCancelAPendingTurn(bool eventsFirst)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("studio/t1", "working")], [Peer.Machine()]);
        await Rename(p, eventsFirst, () => Send(p, Status(1, "idle", terminal: "studio/t1")),
            Event(2, "removed", null, "studio/t1"), Event(3, "created", Terminal("office/t1", "idle"), "office/t1"));
        Assert.AreEqual(AgentStatus.Working, s.Agents.Single().Status);
        Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Event(4, "turn", new { turn = 1 }, "office/t1"));
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        p.Clock.Advance(TimeSpan.FromSeconds(1)); Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod, DataRow("blocked", true), DataRow("working", false)]
    public async Task BufferedRemoteBaselineKeepsOnlyAStillActivePrompt(string state, bool active)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("studio/t1", "working")], [Peer.Machine(id: "stable")]);
        await Send(p, Status(1, "blocked", terminal: "studio/t1"));
        var prompt = s.DrainNotifications().Single();
        Assert.AreEqual(NotificationKind.NeedsInput, prompt.Notification!.Kind);

        await Send(p, Event(2, "created", Terminal("office/t1", state), "office/t1"));
        await p.ListMachines(Peer.Machine("office", "stable"));
        await p.Fence();
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(prompt.Target, s.Agents.Single().Target);
        if (active) Assert.IsEmpty(s.DrainNotifications());
        else Assert.AreEqual(new NotificationChange(prompt.Target, null), s.DrainNotifications().Single());
    }

    [TestMethod]
    public async Task RemoteAvailabilityAndReplacementRecordsAreSilentBaselines()
    {
        using var p = new Peer();
        const string address = "studio/t1";
        await using var s = await Connect(p, [Terminal(address, "working")], [Peer.Machine(id: "stable", state: "unreachable")]);
        await Send(p, Status(1, "blocked", terminal: address));
        Assert.IsEmpty(s.Agents); await p.ListMachines(Peer.Machine(id: "stable")); await p.Fence();
        Assert.AreEqual(AgentStatus.NeedsInput, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(2, "idle", terminal: address));
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await p.PollRemote("stable", "studio", "unreachable"); Assert.IsEmpty(s.Agents); Assert.IsNull(s.DrainNotifications().Single().Notification);
        await p.PollRemote("stable", "studio"); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Event(3, "created", Terminal("t1", "error")), Event(4, "restarted", Terminal("t1", "idle")));
        Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(5, "working"), Status(6, "done"), Line("missed", new { seq = 20, terminals = new[] {
            Terminal("t1", "blocked"), Terminal("t2", "working", parent: "t1") } }));
        await p.ListMachines(Peer.Machine(id: "stable")); await p.Fence();
        p.Clock.Advance(TimeSpan.FromSeconds(1)); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(21, "blocked", terminal: "t2"), Event(22, "removed", null), Status(23, "done", terminal: "t2"));
        Assert.IsEmpty(s.Agents); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(24, "blocked", terminal: "t2")); Assert.IsEmpty(s.DrainNotifications()); // orphan never notifies
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task GatewayLossCompletesIdleSiblingBeforeBlockedRendererReturns(bool backstage)
    {
        var limit = TimeSpan.FromSeconds(4);
        using var p = new Peer();
        using var renderer = new BlockedOutput();
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal("t2", "working", parent: backstage ? "t1" : null)]);
        await using var mux = new HerdrCoreMultiplexer(s);
        var busy = await p.Attach(mux, renderer, "t1");
        var idle = await p.Attach(mux, address: "t2", channel: 5);
        SessionEnd end;
        Task shutdown;
        try
        {
            await p.Write(4, 0, "first"u8.ToArray());
            await renderer.Entered.WaitAsync(limit);
            await p.Write(4, 0, "queued"u8.ToArray());
            await p.Write(5, 0, [65]); await p.Credit(5, 1);
            await Send(p, Status(1, "blocked"), Status(2, "done", terminal: "t2"));
            Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
            bool clearedBeforeEnd = false;
            s.CatalogChanged += () => clearedBeforeEnd = s.Terminals.Count == 0 && !s.GatewayEnded.IsCompleted;

            p.Dispose();
            end = await s.GatewayEnded.WaitAsync(limit);
            Assert.IsTrue(clearedBeforeEnd);
            Assert.AreEqual(EndKind.Disconnected, end.Kind);
            Assert.IsTrue(idle.Completion.IsCompleted);
            Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, end.Message), await idle.Completion);
            p.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.IsEmpty(s.Agents); Assert.IsEmpty(s.Terminals);
            Assert.AreEqual(new NotificationChange(new("peer", "t1"), null), s.DrainNotifications().Single());
            shutdown = s.DisposeAsync().AsTask();
            Assert.IsFalse(busy.Completion.IsCompleted);
            Assert.IsFalse(s.Completion.IsCompleted);
            Assert.IsFalse(shutdown.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(await idle.Completion, await busy.Completion.WaitAsync(limit));
        CollectionAssert.AreEqual("first"u8.ToArray(), renderer.Bytes);
        Assert.AreEqual(end, await s.Completion.WaitAsync(limit));
        await shutdown.WaitAsync(limit);
    }

    [TestMethod]
    public async Task RestartOwnsItsSeenWatermarkEvenWhileThePreviousWriteIsInFlight()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "idle", turn: 8, labels: Seen("0"))], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1")); int previous = await Label(p, "t1", "8");
        await Send(p, Event(1, "restarted", Terminal("t1", "done", turn: 1, labels: Seen("0"))));
        await p.Refuse(previous); int current = await Label(p, "t1", "1");
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await p.Reply(current, new { }); await p.Fence();
        await p.Detach(pane, 4);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task IncompleteAndMalformedReportsCannotEscapeInDisconnectDetails(bool incomplete)
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working")]);
        byte[] prefix = "{\"method\":\"event\",\"params\":{\"data\":{\"status\":{\"msg\":\"private message\",\"title\":\"private title\""u8.ToArray();
        await p.Write(9, 0, prefix); await p.Credit(9, prefix.Length);
        if (incomplete) p.Dispose(); else await p.Write(9, 0, "INVALID\n"u8.ToArray());
        var end = await s.Completion.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.AreEqual(EndKind.Disconnected, end.Kind); Assert.DoesNotContain("private", end.Message);
        Assert.IsEmpty(s.Agents); Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod]
    public async Task ReconnectingAViewedRemoteDoesNotUndoAnotherClientsMarkUnread()
    {
        using var p = new Peer(); const string address = "studio/t1";
        await using var s = await Connect(p, [Terminal(address, "idle", turn: 8, labels: Seen("7"))],
            machines: [Peer.Machine(id: "stable")], actions: true);
        var target = new TerminalRef("stable", "t1");
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: address);
        s.Watch(target); int id = await Label(p, "stable/t1", "8");
        await p.Reply(id, new { }); await Send(p, Event(1, "labels", new { labels = Seen("8") }, address));
        p.AdvancePoll(); await p.ListMachines(Peer.Machine(id: "stable", state: "unreachable"));
        Assert.IsEmpty(await p.Expect(4, 2)); // Keep CLOSE outstanding through reconnection.
        await Send(p, Event(2, "labels", new { labels = Seen("7") }, address));
        await p.ListMachines(Peer.Machine(id: "stable"));
        s.Watch(target); // A stale activation cannot re-watch the retired route.
        await p.Fence(); Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await p.Write(4, 2, []); Assert.AreEqual(AttachmentEndKind.Detached, (await pane.Completion).Kind);
    }

    [TestMethod]
    public async Task AnUnseenFinishStaysUnreadAcrossAnUnchangedSnapshot()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working")]);
        await Send(p, Status(1, "idle"), Turn(2, 1)); Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await Send(p, Line("missed", new { seq = 4, terminals = new[] { Terminal("t1", "idle", turn: 1) } }));
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        Assert.IsEmpty(s.DrainNotifications()); // Leave the already-delivered notification active.
        await Send(p, Line("missed", new { seq = 5, terminals = new[] { Terminal("t1", "idle", turn: 1, labels: Seen("1")) } }));
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsNull(s.DrainNotifications().Single().Notification);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ResyncPreservesAnOutstandingPromptUntilSeenOrResolved(bool markedSeen)
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working", turn: 1)]);
        await Send(p, Status(1, "blocked", "question"), Turn(2, 2, "blocked"));
        Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
        await Send(p, Line("missed", new { seq = 3, terminals = new[] { Terminal("t1", "error", kind: "question", turn: 2) } }));
        Assert.AreEqual(AgentStatus.NeedsInput, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Line("missed", new { seq = 4, terminals = new[] {
            Terminal("t1", markedSeen ? "blocked" : "working", turn: 2, labels: markedSeen ? Seen("2") : null) } }));
        Assert.AreEqual(markedSeen ? AgentStatus.NeedsInput : AgentStatus.Working, s.Agents.Single().Status);
        Assert.IsNull(s.DrainNotifications().Single().Notification);
    }

    [TestMethod]
    public async Task ResyncToAnotherUnreadTurnWithdrawsTheOldCompletionWithoutCreatingANewOne()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working", labels: Seen("0"))]);
        await Send(p, Status(1, "idle"), Turn(2, 1)); Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await Send(p, Line("missed", new { seq = 4, terminals = new[] { Terminal("t1", "done", turn: 2, labels: Seen("0")) } }));
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status); Assert.IsNull(s.DrainNotifications().Single().Notification);
    }

    [TestMethod]
    public async Task ASharedWatermarkAlreadyCoveringTheNumberedFinishSuppressesDone()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working", turn: 7, labels: Seen("8"))]);
        await Send(p, Status(1, "idle"), Turn(2, 8));
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task FallbackFinishUsesLocalUnreadnessUntilTheGatewayNumbersTheTurn(bool timeout)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", turn: 1, labels: Seen("1"))], actions: true);
        await Send(p, Status(1, "idle"));
        if (timeout) p.Clock.Advance(TimeSpan.FromMilliseconds(250)); else await Send(p, Event(2, "title", new { title = "New" }));
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1")); s.Watch(null); await p.Fence(); // no write for an invented turn 2
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsNull(s.DrainNotifications().Single().Notification);
        var turn = Turn(3, 2); await p.Write(9, 0, turn);
        int id = await Label(p, "t1", "2"); await p.Credit(9, turn.Length); await p.Reply(id, new { });
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task SeenPromptResolutionRetractsInsteadOfNotifyingDone()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "idle", turn: 1, labels: Seen("1"))]);
        await Send(p, Status(1, "error")); Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
        await Send(p, Status(2, "idle")); Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        Assert.IsNull(s.DrainNotifications().Single().Notification);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ADelayedTurnAfterFallbackStillBelongsToTheWatchedFinish(bool timeout)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", labels: Seen("0"))], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1")); await Send(p, Status(1, "idle")); s.Watch(null);
        if (timeout) p.Clock.Advance(TimeSpan.FromMilliseconds(250));
        else await Send(p, Event(2, "title", new { title = "New tab" }));
        var turn = Turn(3, 1); await p.Write(9, 0, turn);
        int id = await Label(p, "t1", "1"); await p.Credit(9, turn.Length);
        await p.Reply(id, new { }); await p.Fence();
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task AnOlderCoreUsesTheSharedValueWhenAvailableAndLocalReadStateOtherwise()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "idle", turn: 8, labels: Seen("7"))]);
        var target = new TerminalRef("peer", "t1");
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(target); Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        s.Watch(null); Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status); // no shared write was possible
        s.Watch(target); Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); s.Watch(null);
        await Send(p, Event(1, "labels", new { labels = Seen(7) })); // not a decimal string: use local read history
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); await p.Fence();
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task RefusingAWriteAfterStatusClearsDoesNotPublishANonAgent()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "idle", turn: 8, labels: Seen("7"))], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1")); int id = await Label(p, "t1", "8"); s.Watch(null);
        await Send(p, Status(1, null)); int changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);
        await p.Refuse(id); await p.Fence(); Assert.AreEqual(0, changes); Assert.IsEmpty(s.Agents);
        await Send(p, Status(2, "idle")); Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        await p.Detach(pane, 4);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task SettlingAnUnwatchedPromptDoesNotPublishItTwice(bool timeout)
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working")]);
        await Send(p, Status(1, "blocked")); Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
        int changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);
        if (!timeout) await Send(p, Event(2, "title", new { title = "✳ Public tab" }));
        p.Clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.AreEqual(0, changes); Assert.AreEqual(AgentStatus.NeedsInput, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod]
    public async Task EarlierLabelEchoDoesNotUndoANewerWatchedTurn()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working")], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1")); int first = await Label(p, "t1", "0");
        await Send(p, Status(1, "idle"), Turn(2, 1));
        await Send(p, Event(3, "labels", new { labels = Seen("0") }));
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await p.Reply(first, new { }); int second = await Label(p, "t1", "1");
        await Send(p, Event(4, "labels", new { labels = Seen("1") })); await p.Reply(second, new { }); await p.Fence();
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task ResyncPreservesAnObservedTurnStillQueuedBehindAnEarlierWrite()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working")], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1")); int first = await Label(p, "t1", "0");
        await Send(p, Turn(1, 1, "working")); s.Watch(null);
        await Send(p, Line("missed", new { seq = 5, terminals = new[] { Terminal("t1", "idle", turn: 1) } }));
        await p.Reply(first, new { });
        int next = await Label(p, "t1", "1"); await p.Reply(next, new { }); await p.Fence();
        Assert.IsEmpty(s.DrainNotifications());
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task WatchingWorkingToBlockedAcknowledgesItsTurnWithoutDelayingThePrompt()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", labels: Seen("0"))], actions: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(new("peer", "t1"));
        await Send(p, Status(1, "blocked", "question"));
        Assert.AreEqual(AgentStatus.NeedsInput, s.Agents.Single().Status);
        s.Watch(null);
        var turn = Turn(2, 1, "blocked"); await p.Write(9, 0, turn);
        int id = await Label(p, "t1", "1"); await p.Credit(9, turn.Length);
        await p.Reply(id, new { }); await p.Fence();
        Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(3, "idle")); // resolved while unwatched, but the reported turn has already been seen
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task WatchingTheEndPersistsTheFollowingTurnEvenAfterLookingAway()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", turn: 8, labels: Seen("8"))], actions: true);
        var target = new TerminalRef("peer", "t1");
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        s.Watch(target);
        await Send(p, Status(1, "done")); s.Watch(null);
        var turn = Turn(2, 9, "done"); await p.Write(9, 0, turn);
        int id = await Label(p, "t1", "9"); await p.Credit(9, turn.Length);
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Event(3, "labels", new { labels = Seen("9") })); await p.Reply(id, new { });
        s.Watch(target);
        await Send(p, Event(4, "labels", new { labels = Seen("8") })); // another client explicitly marks unread
        s.Watch(target); await p.Fence();
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task SharedReadCancelsUndrainedAlertsWithoutHidingAnOutstandingPrompt()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", turn: 1), Terminal("t2", "working")]);
        await Send(p, Status(1, "error", "unknown"), Status(2, "done", terminal: "t2"),
            Event(3, "turn", new { turn = 1, state = "done" }, "t2"));
        Assert.IsNull(s.Agents[0].RequestedInput);
        await Send(p, Event(4, "labels", new { labels = Seen("1") }), Event(5, "labels", new { labels = Seen("1") }, "t2"));
        CollectionAssert.AreEqual(new[] { AgentStatus.NeedsInput, AgentStatus.Idle }, s.Agents.Select(a => a.Status).ToArray());
        var changes = s.DrainNotifications(); Assert.HasCount(2, changes);
        Assert.IsTrue(changes.All(change => change.Notification == null));
    }


    static object Seen(object value) => new Dictionary<string, object> { ["porchlight.space"] = "work", ["porchlight.seen"] = value };
    static byte[] Turn(int seq, ulong turn, string state = "idle") => Event(seq, "turn", new { turn, state });

    [TestMethod]
    [DataRow("same frame")]
    [DataRow("next frame")]
    [DataRow("timeout")]
    [DataRow("next event")]
    public async Task WorkingEndsOnceWithoutAnIntermediateIdle(string settle)
    {
        using var peer = new Peer();
        await using var s = await Connect(peer, [Terminal("t1", "working")]);
        if (settle == "same frame") await Send(peer, Status(1, "idle"), Turn(2, 1));
        else
        {
            await Send(peer, Status(1, "idle"));
            peer.Clock.Advance(TimeSpan.FromMilliseconds(249));
            Assert.AreEqual(AgentStatus.Working, s.Agents.Single().Status);
            Assert.IsEmpty(s.DrainNotifications());
            var directory = s.Directory;
            var changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);
            if (settle == "next frame") await Send(peer, Turn(2, 1));
            else if (settle == "timeout") peer.Clock.Advance(TimeSpan.FromMilliseconds(1));
            else await Send(peer, Event(2, "title", new { title = "✳ Public tab" })); // unchanged metadata
            Assert.AreEqual(1, changes);
            if (settle != "next frame") Assert.AreSame(directory, s.Directory);
        }
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await Send(peer, Turn(3, 1), Status(4, "done")); // a different non-busy word is still the same finish
        peer.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod]
    public async Task MalformedEventPayloadsDoNotEraseReportsOrDisconnect()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working")]);
        int seq = 0;
        foreach (var type in new[] { "status", "turn", "labels" })
            await Send(p, Line("event", new { seq = ++seq, type, terminal = "t1" }), Event(++seq, type, null), Event(++seq, type, 42));
        Assert.AreEqual(AgentStatus.Working, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(++seq, "blocked"));
        Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
    }

    [TestMethod]
    public async Task LiveStatusWithoutTimestampOrAppUsesTheRunningProgram()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working", ms: 14),
            new { address = "t2", state = "live", labels = Peer.Labels, argv = new[] { "pwsh.exe" } }]);
        var report = new { status = new { state = "blocked" } };
        await Send(p, Event(1, "status", report), Event(2, "status", report, "t2"));
        CollectionAssert.AreEqual(new[] { "Git Changes", "pwsh" }, s.Agents.Select(a => a.App).ToArray());
        Assert.IsTrue(s.Agents.All(a => a.StatusMs == null));
    }

    [TestMethod]
    public async Task ConcurrentReadersAndWatchersDoNotWaitForLabelConfirmation()
    {
        using var p = new Peer(); await using var s = await Connect(p, [Terminal("t1", "working")], actions: true);
        await Send(p, Status(1, "idle"), Turn(2, 1));
        var target = new TerminalRef("peer", "t1");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);
        await using var mux = new HerdrCoreMultiplexer(s);
        var pane = await p.Attach(mux, address: "t1");
        var workers = Enumerable.Range(0, 8).Select(async i => {
            await ready.Task.ConfigureAwait(false);
            for (int n = 0; n < 128; n++)
                if (i % 2 == 0) s.Watch(target);
                else
                {
                    var row = s.Agents.Single(); Assert.AreSame(s.Directory.Terminals.Single(), row.Terminal);
                    Assert.IsTrue(s.DrainNotifications().All(c => c.Target == target));
                }
        }).ToArray();
        ready.SetResult(); await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(4));
        int id = await Label(p, "t1", "1"); await p.Fence(); // exactly one write; still no reply
        Assert.AreEqual(0, changes); Assert.AreEqual(AgentStatus.Idle, s.Agents.Single().Status);
        await p.Reply(id, new { });
        await p.Detach(pane, 4);
    }

    [TestMethod]
    public async Task CyclicParentReportsNeverAppearOrNotify()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", parent: "t1"), Terminal("t2", "working", parent: "t3"),
            Terminal("t3", "working", parent: "peer/t2"), Terminal("t4", "working", parent: "t3")]);
        await Send(p, Status(1, "blocked"), Status(2, "blocked", terminal: "t2"));
        Assert.IsEmpty(s.Agents);
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod]
    public async Task RosterOrdersRootAttentionByAgeAndIncludesBackstageShortcuts()
    {
        using var peer = new Peer();
        await using var s = await Connect(peer, [Terminal("t1", "working", ms: 8), Terminal("t2", "working", ms: 1), Terminal("t8", "working", parent: "test/t1"),
            Terminal("t3", "blocked", ms: 22), Terminal("t4", "error"), Terminal("t5", "error", ms: 11),
            Terminal("t6", "done", turn: 1, ms: 33, labels: Seen("0")), Terminal("t7", "idle", turn: 1, ms: 11, labels: Seen("0")),
            Terminal("studio/t1", "idle"), Terminal("studio/t2", "working", parent: "t1"),
            Terminal("studio/t3", "blocked", parent: "studio/t1"), Terminal("studio/t4", "working", parent: "t9")],
            machines: [Peer.Machine(id: "remote")]);
        CollectionAssert.AreEqual(new[] { "t5", "t3", "t4", "t7", "t6", "t1", "t2", "studio/t1" },
            s.Agents.Select(a => a.Terminal.Address).ToArray());
        CollectionAssert.AreEqual(new[] { "studio/t2", "t8" },
            s.Agents.Single(a => a.Target == new TerminalRef("peer", "t1")).Backstage.Select(t => t.Address).ToArray());
        Assert.AreEqual("studio/t3", s.Agents[^1].Backstage.Single().Address);
    }

    [TestMethod]
    public async Task SnapshotShowsOnlyReportingAgentsUsingThePublishedDirectoryAndSafeDisplayFields()
    {
        using var peer = new Peer();
        await using var session = await Connect(peer, [Terminal("t1", "working", ""), Terminal("t2", null),
            Terminal("t3", "error", "claude-code", ms: 14, kind: "auth"), Terminal("t4", "future"), Peer.Target()]);
        var agents = session.Agents;
        Assert.AreSame(agents, session.Agents);
        CollectionAssert.AreEqual(new[] { "t3", "t1" }, agents.Select(a => a.Target.LocalId).ToArray());
        var first = agents[0];
        Assert.AreEqual(new TerminalRef("peer", "t3"), first.Target);
        Assert.AreSame(session.Directory.Machines.Single(), first.Machine);
        Assert.AreSame(session.Directory.Terminals.Single(t => t.Address == "t3"), first.Terminal);
        Assert.AreEqual(("Claude Code", AgentStatus.NeedsInput, InputRequest.Auth, 14UL),
            (first.App, first.Status, first.RequestedInput, first.StatusMs));
        Assert.AreEqual("Git Changes", agents[1].App);
        Assert.IsNull(agents[1].RequestedInput);
        Assert.AreEqual("Public tab", session.Terminals.Single(t => t.Address == "t2").Title);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(agents));
    }
}
