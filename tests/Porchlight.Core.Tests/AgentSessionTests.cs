using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class AgentSessionTests
{
    static object Terminal(string address, string? state, string? app = "pi", ulong turn = 0, ulong? ms = null,
        string? kind = null, string? parent = null, object? labels = null) => new {
        address, state = "live", status = new { state, app, kind, msg = "private message", title = "private title" },
        turn, status_ms = ms, parent, labels, foreground = new { argv = new[] { "tig" } }, title = "✳ Public tab"
    };

    static async Task<CoreSession> Connect(Peer peer, object[] terminals, TimeProvider? clock = null, object[]? machines = null, bool actions = false)
    {
        var opening = peer.Open(time: clock);
        await peer.Hello(machines: machines != null, kill: actions, run: actions, label: actions);
        if (machines != null) await peer.Reply((await peer.Request("machine.list")).Id, new { machines });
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
    public async Task OnlyEdgesNotifyAndFlapsCoalesceEvenInsideOneFrame()
    {
        using var peer = new Peer();
        await using var s = await Connect(peer, [Terminal("t1", "working"), Terminal("t2", "blocked", kind: "permission")]);
        Assert.IsEmpty(s.DrainNotifications());
        await Send(peer, Status(1, "blocked", "question"));
        var target = new TerminalRef("peer", "t1");
        Assert.AreEqual(new AgentNotification(target, NotificationKind.NeedsInput, InputRequest.Question,
            "Pi", "Local", "Unassigned", "Public tab"), s.DrainNotifications().Single().Notification);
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
    public async Task WatchCancelsOnlyItsTargetAndRemembersWatchingAcrossTurnSettle()
    {
        using var peer = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await Connect(peer, [Terminal("t1", "working"), Terminal("t2", "working")], clock);
        var t1 = new TerminalRef("peer", "t1");
        await Send(peer, Status(1, "blocked"), Status(2, "blocked", terminal: "t2"));
        var events = 0; s.CatalogChanged += () => Interlocked.Increment(ref events);
        s.Watch(t1); s.Watch(t1);
        Assert.AreEqual(0, events);
        Assert.AreEqual("t2", s.DrainNotifications().Single().Target.Address);
        s.Watch(new("peer", "t2"));
        Assert.IsNull(s.DrainNotifications().Single().Notification); // already delivered
        s.Watch(null);
        await Send(peer, Status(3, "idle")); // blocked → idle, no turn event on this older core
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single(a => a.Target == t1).Status);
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
        await Send(peer, Event(10, "labels", new { labels = Seen("2") }));
        Assert.IsNull(s.DrainNotifications().Single().Notification);
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == t1).Status);
        await peer.Fence(); // no unsupported label RPC
    }

    static async Task<int> Label(Peer p, string route, string turn)
    {
        var (id, args) = await p.Request("terminal.label");
        Assert.AreEqual(1, id % 2);
        Assert.AreEqual(route, args.GetProperty("terminal").GetString());
        Assert.AreEqual(turn, args.GetProperty("labels").GetProperty("herdr.seen").GetString());
        return id;
    }

    [TestMethod]
    public async Task LabelWritesArePinnedCoalescedAndIndependentOfKillAndRun()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", labels: Seen("malformed")),
            Terminal("studio/t1", "done", turn: 8, labels: Seen("7"))],
            machines: [new { id = "stable", name = "studio", state = "connected" }], actions: true);
        var remote = new TerminalRef("stable", "studio/t1");
        var local = new TerminalRef("peer", "t1");
        s.Watch(new("stale", "studio/t1")); s.Watch(remote); s.Watch(local);
        int remoteId = await Label(p, "stable/t1", "8"), localId = await Label(p, "t1", "0");
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == remote).Status);
        var kill = s.KillTerminalAsync("t1", "peer");
        int killId = (await p.Request("terminal.kill")).Id;
        var launch = s.CreateShellAsync(s.Directory.Machines[0], null);
        int runId = (await p.Request("terminal.run")).Id;
        Assert.AreEqual(4, new[] { remoteId, localId, killId, runId }.Distinct().Count());
        await p.Refuse(runId); await Assert.ThrowsExactlyAsync<CoreException>(() => launch);
        await p.Reply(killId, new { }); await kill;
        await Send(p, Turn(1, 1, "working"), Turn(2, 2, "working"));
        s.Watch(null); await p.Reply(localId, new { });
        int newest = await Label(p, "t1", "2");
        await p.Reply(newest, new { }); await p.Refuse(remoteId); await p.Fence();
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single(a => a.Target == remote).Status); // optimistic 8 rolled back
        s.Watch(remote); s.Watch(remote); await p.Fence(); // refusal never spin-retries turn 8
        await Send(p, Event(3, "labels", new { labels = Seen("10") }, "studio/t1"));
        s.Watch(null); s.Watch(remote); await p.Fence(); // never lower 10 to 8
        Assert.AreEqual(AgentStatus.Idle, s.Agents.Single(a => a.Target == remote).Status);
    }

    [TestMethod]
    [DataRow("cleared")]
    [DataRow("unknown")]
    [DataRow("finished")]
    [DataRow("lost")]
    [DataRow("removed")]
    public async Task LossOfReportingRetractsButNeverFinishesEvenWithAPendingTurn(string cause)
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal("t2", "working")], clock);
        byte[] Lose(int seq, string address) => cause switch {
            "cleared" => Status(seq, null, terminal: address), "unknown" => Status(seq, "future", terminal: address),
            _ => Event(seq, cause, null, address)
        };
        await Send(p, Status(1, "blocked"), Status(2, "done", terminal: "t2"));
        Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
        await Send(p, Lose(3, "t1"), Lose(4, "t2"), Turn(5, 1));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsEmpty(s.Agents);
        Assert.AreEqual(new NotificationChange(new("peer", "t1"), null), s.DrainNotifications().Single());
    }

    [TestMethod]
    public async Task RemoteAvailabilityAndReplacementRecordsAreSilentBaselines()
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        const string address = "studio/t1";
        static object Route(string state) => new { id = "stable", name = "studio", state };
        await using var s = await Connect(p, [Terminal(address, "working")], clock, [Route("unreachable")]);
        async Task Availability(string state)
        {
            s.RefreshMachines(); await p.Reply((await p.Request("machine.list")).Id, new { machines = new[] { Route(state) } }); await p.Fence();
        }
        await Send(p, Status(1, "blocked", terminal: address));
        Assert.IsEmpty(s.Agents); await Availability("connected");
        Assert.AreEqual(AgentStatus.NeedsInput, s.Agents.Single().Status); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(2, "idle", terminal: address));
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await Availability("unreachable"); Assert.IsEmpty(s.Agents); Assert.IsNull(s.DrainNotifications().Single().Notification);
        await Availability("connected"); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Event(3, "created", Terminal("t1", "error")), Event(4, "restarted", Terminal("t1", "idle")));
        Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(5, "working"), Status(6, "done"), Line("missed", new { seq = 20, terminals = new[] {
            Terminal("t1", "blocked"), Terminal("t2", "working", parent: "t1") } }));
        clock.Advance(TimeSpan.FromSeconds(1)); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(21, "blocked", terminal: "t2"), Event(22, "removed", null), Status(23, "done", terminal: "t2"));
        Assert.AreEqual("t2", s.Agents.Single().Target.Address); Assert.IsEmpty(s.DrainNotifications());
        await Send(p, Status(24, "blocked", terminal: "t2")); Assert.IsEmpty(s.DrainNotifications()); // orphan never notifies
    }

    [TestMethod]
    public async Task GatewayLossClearsLiveRosterRetractsAlertsAndCancelsTurnSettle()
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await Connect(p, [Terminal("t1", "working"), Terminal("t2", "working")], clock);
        await Send(p, Status(1, "blocked"), Status(2, "done", terminal: "t2"));
        Assert.AreEqual(NotificationKind.NeedsInput, s.DrainNotifications().Single().Notification!.Kind);
        p.Dispose(); await s.Completion.WaitAsync(TimeSpan.FromSeconds(4));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsEmpty(s.Agents); Assert.IsEmpty(s.Directory.Terminals);
        Assert.AreEqual(new NotificationChange(new("peer", "t1"), null), s.DrainNotifications().Single());
    }

    [TestMethod]
    public async Task WatchingTheEndPersistsTheFollowingTurnEvenAfterLookingAway()
    {
        using var p = new Peer();
        await using var s = await Connect(p, [Terminal("t1", "working", turn: 8, labels: Seen("8"))], actions: true);
        var target = new TerminalRef("peer", "t1");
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

    static object Seen(object value) => new Dictionary<string, object> { ["herdr.seen"] = value };
    static byte[] Turn(int seq, ulong turn, string state = "idle") => Event(seq, "turn", new { turn, state });

    [TestMethod]
    [DataRow("same frame")]
    [DataRow("next frame")]
    [DataRow("timeout")]
    [DataRow("next event")]
    public async Task WorkingEndsOnceWithoutAnIntermediateIdle(string settle)
    {
        using var peer = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await Connect(peer, [Terminal("t1", "working")], clock);
        if (settle == "same frame") await Send(peer, Status(1, "idle"), Turn(2, 1));
        else
        {
            await Send(peer, Status(1, "idle"));
            clock.Advance(TimeSpan.FromMilliseconds(249));
            Assert.AreEqual(AgentStatus.Working, s.Agents.Single().Status);
            Assert.IsEmpty(s.DrainNotifications());
            var changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);
            if (settle == "next frame") await Send(peer, Turn(2, 1));
            else if (settle == "timeout") clock.Advance(TimeSpan.FromMilliseconds(1));
            else await Send(peer, Event(2, "title", new { title = "✳ Public tab" })); // unchanged metadata
            Assert.AreEqual(1, changes);
        }
        Assert.AreEqual(AgentStatus.Done, s.Agents.Single().Status);
        Assert.AreEqual(NotificationKind.Done, s.DrainNotifications().Single().Notification!.Kind);
        await Send(peer, Turn(3, 1), Status(4, "done")); // a different non-busy word is still the same finish
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsEmpty(s.DrainNotifications());
    }

    [TestMethod]
    public async Task RosterOrdersAttentionByAgeAndNestsOnlyUnderTheSameMachine()
    {
        using var peer = new Peer();
        await using var s = await Connect(peer, [Terminal("t1", "working", ms: 8), Terminal("t2", "working", ms: 1),
            Terminal("t3", "blocked", ms: 22), Terminal("t4", "error"), Terminal("t5", "error", ms: 11),
            Terminal("t6", "done", turn: 1, ms: 33, labels: Seen("0")), Terminal("t7", "idle", turn: 1, ms: 11, labels: Seen("0")),
            Terminal("studio/t1", "idle"), Terminal("studio/t2", "working", parent: "t1"),
            Terminal("studio/t3", "blocked", parent: "studio/t1"), Terminal("studio/t4", "working", parent: "t9")],
            machines: [new { id = "remote", name = "studio", state = "connected" }]);
        CollectionAssert.AreEqual(new[] { "t5", "t4", "t3", "t7", "t6", "t1", "t2", "studio/t4", "studio/t1" },
            s.Agents.Select(a => a.Target.Address).ToArray());
        CollectionAssert.AreEqual(new[] { "studio/t3", "studio/t2" }, s.Agents[^1].SubAgents.Select(a => a.Target.Address).ToArray());
    }

    [TestMethod]
    public async Task SnapshotShowsOnlyReportingAgentsUsingThePublishedDirectoryAndSafeDisplayFields()
    {
        using var peer = new Peer();
        await using var session = await Connect(peer, [Terminal("t1", "working", ""), Terminal("t2", null),
            Terminal("t3", "error", "claude-code", ms: 14, kind: "auth"), Terminal("t4", "future"), Peer.Target()]);
        var agents = session.Agents;
        Assert.AreSame(agents, session.Agents);
        CollectionAssert.AreEqual(new[] { "t3", "t1" }, agents.Select(a => a.Target.Address).ToArray());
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
