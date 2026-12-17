using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class RemoteTests
{
    const string Alias = "studio", Id = "core-studio", Local = Peer.Address, Remote = Alias + "/" + Local;
    static object Machine(string name = Alias, string id = Id, string state = "connected") => new { id, name, state };
    static Task Machines(Peer p, params object[] machines) => p.Reply(4, new { machines });

    static async Task<CoreSession> Open(Peer p)
    {
        var open = p.Open();
        await p.Hello(machines: true);
        await p.Call("machine.list"); await Machines(p, Machine(), Machine("empty", "other"), Machine("away", "absent", "needs_login"));
        await p.Call("events.subscribe");
        await p.Reply(2, new { channel = 9, seq = 80, terminals = new[] { Peer.Owned(Local), Peer.Owned(Remote),
            Peer.Owned("away/t1"), Peer.Owned("ghost/t1"), Peer.Owned("studio/nested/t4") } });
        return await open;
    }

    static async Task<CoreSession> OpenConnecting(Peer p, FakeTimeProvider clock, object[]? machines = null, bool metadata = false, params object[] terminals)
    {
        var open = p.Open(time: clock);
        await p.Hello(machines: true, docs: metadata, exec: metadata, save: metadata);
        await p.Call("machine.list"); await Machines(p, machines ?? [Machine(state: "connecting")]);
        await p.Call("events.subscribe"); await p.Reply(2, new { channel = 9, seq = 80, terminals });
        return await open;
    }

    static async Task ExpectMachinePoll(Peer p, FakeTimeProvider clock)
    {
        clock.Advance(TimeSpan.FromMilliseconds(999)); await p.Fence();
        clock.Advance(TimeSpan.FromMilliseconds(1)); await p.Call("machine.list");
    }

    [TestMethod]
    public async Task ConnectingRemoteLoadsItsSavedSpaceWhileAnotherKeepsDialingWithoutTerminalEvents()
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        var dialing = Machine("away", "second", "connecting");
        await using var s = await OpenConnecting(p, clock, [Machine(state: "connecting"), dialing], metadata: true);
        var local = s.Directory.Machines.Single(m => m.IsLocal);
        var layout = Peer.Layout(Peer.Space("sp1", "/Saved"));
        await p.Reply(await p.ReadDocument(), layout); await p.Fence();
        Assert.AreEqual("Saved", s.Directory.SpacesFor(local).Single().DisplayName);
        Assert.AreEqual("connecting", s.Directory.Machines.Single(m => m.Id == Id).State);

        await ExpectMachinePoll(p, clock); await Machines(p, Machine(), dialing);
        int id = await p.ReadDocument(Id);
        await p.Reply(id, layout); await p.Fence();
        var remote = s.Directory.Machines.Single(m => m.Id == Id);
        Assert.IsTrue(remote.Available);
        Assert.AreEqual("Saved", s.Directory.SpacesFor(remote).Single().DisplayName);
        await ExpectMachinePoll(p, clock); await Machines(p, Machine(), Machine("away", "second", "needs_login"));
        await p.Fence(); Assert.AreEqual("needs_login", s.Directory.Machines.Single(m => m.Id == "second").State);
        clock.Advance(TimeSpan.FromSeconds(9)); await p.Fence();
    }

    [TestMethod]
    public async Task EmptyRosterTracksIdleMembershipAndReloadsOnlyReconnectedLayoutsOnMissed()
    {
        using var p = new Peer();
        await using var s = await OpenConnecting(p, p.Clock, [], metadata: true);
        await p.ReplyLayout(); await p.Fence();
        p.AdvancePoll(); await p.Call("machine.list"); await Machines(p, Machine());
        int read = await p.ReadDocument(Id);
        await p.Reply(read, Peer.Layout(Peer.Space("saved", "/Saved"))); await p.Fence();
        var remote = s.Directory.FindMachine(Id)!;
        await p.PollRemote(Id, "office");
        Assert.AreEqual("office", s.Directory.FindMachine(Id)!.Name);
        Assert.AreEqual("Saved", s.Directory.SpacesFor(remote).Single().DisplayName);
        await p.PollRemote(Id, "office", "connecting");
        Assert.IsEmpty(s.Directory.SpacesFor(remote));
        await ExpectMachinePoll(p, p.Clock); await Machines(p, Machine("office", state: "needs_login")); await p.Fence();
        int missed = await p.WriteMissed(81, Peer.Target("office/t2"));
        await p.Reply(await p.ReadDocument(), Peer.Layout()); // missed also invalidates Local.
        await p.Credit(9, missed); await p.Call("machine.list"); await Machines(p, Machine("office"));
        await p.Reply(await p.ReadDocument(Id), Peer.Layout(Peer.Space("saved", "/Updated", "t2"))); await p.Fence();
        Assert.AreEqual("Updated", s.Terminals.Single().Space.DisplayName);
        await p.TerminalEvent(82, "office/t2", "removed", null);
        await p.Call("machine.list"); await Machines(p); await p.Fence();
        Assert.IsEmpty(s.Terminals); Assert.IsNull(s.Directory.FindMachine(Id));
        await p.PollRemote(Id, "empty", "unreachable");
        p.AdvancePoll(); await p.Call("machine.list"); await Machines(p); await p.Fence();
        Assert.IsTrue(s.Directory.Machines.Single().IsLocal);
    }

    [TestMethod]
    public async Task SlowRemoteDoesNotReloadLocalMetadataAndAdoptsItsBufferedTerminalOnlyAfterRead()
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        var local = new { address = Local, state = "live", cwd = "/repo/src" };
        var remote = new { address = Remote, state = "live", labels = new Dictionary<string, string> { ["porchlight.space"] = "sp1" } };
        await using var s = await OpenConnecting(p, clock, metadata: true, terminals: [local]);
        await p.ReplyLayout(Peer.Space("sp1", "", Local));
        await p.Reply((await p.Request("machine.exec")).Id, new { code = 0, stdout = Convert.ToBase64String("/repo\nmain\n"u8) });
        await p.Fence(); Assert.AreEqual("repo", s.Terminals.Single().Space.DisplayName);
        int changes = 0; s.CatalogChanged += () => Interlocked.Increment(ref changes);

        await ExpectMachinePoll(p, clock);
        clock.Advance(TimeSpan.FromMinutes(2)); await p.Fence();
        await Machines(p, Machine(state: "connecting")); await p.Fence();
        Assert.AreEqual(0, changes);
        await ExpectMachinePoll(p, clock);
        clock.Advance(TimeSpan.FromMinutes(2)); await p.Fence(); // No overlapping list.
        byte[] created = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new {
            seq = 81, type = "created", terminal = Remote, data = remote } }), 10];
        await p.Write(9, 0, created); await p.Credit(9, created.Length);
        Assert.AreEqual(Local, s.Terminals.Single().Address); // Remote arrival preceded the route becoming visible.
        changes = 0;
        await Machines(p, Machine());
        int read = await p.ReadDocument(Id);
        await p.Fence(); // Neither a remote write before its read, nor a redundant Local lookup.
        Assert.AreEqual(1, changes); Assert.AreEqual("repo", s.Terminals.Single(t => t.Address == Local).Space.DisplayName);
        Assert.IsTrue(s.Directory.AwaitingLayout(s.Directory.Machines.Single(m => !m.IsLocal)));
        await p.Reply(read, new { version = 7, value = new { schema = 1, spaces = new[] { Peer.Space("sp1", "/Studio") } } });
        var (save, write) = await p.Request("doc.set"); Assert.AreEqual(Id, write.GetProperty("on").GetString());
        Assert.AreEqual(7, write.GetProperty("version").GetInt32());
        await p.Reply(save, new { version = 8 }); await p.Fence();
        Assert.AreEqual("Studio", s.Terminals.Single(t => t.Address == Remote).Space.DisplayName);
    }

    [TestMethod, DataRow("needs_login"), DataRow("needs_update"), DataRow("unreachable"), DataRow("unavailable")]
    public async Task ConnectingRemoteSlowsToSilentSteadyChecksOnSettledError(string state)
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await OpenConnecting(p, clock);
        await ExpectMachinePoll(p, clock);
        await Machines(p, Machine(state: state)); await p.Fence();
        Assert.AreEqual(state, s.Directory.Machines.Single(m => !m.IsLocal).State);
        int changes = 0; s.CatalogChanged += () => changes++;
        clock.Advance(TimeSpan.FromMilliseconds(9999)); await p.Fence();
        clock.Advance(TimeSpan.FromMilliseconds(1)); await p.Call("machine.list");
        await Machines(p, Machine(state: state)); await p.Fence();
        Assert.AreEqual(0, changes);
    }

    [TestMethod]
    public async Task AnOfflineAliasHintDuringAPollGetsOneChanceToResolve()
    {
        using var p = new Peer();
        await using var s = await OpenConnecting(p, p.Clock, [Machine(state: "unreachable")]);
        p.AdvancePoll(); await p.Call("machine.list");
        await p.TerminalEvent(81, Remote, "created", Peer.Owned(Remote));
        await Machines(p, Machine(state: "unreachable")); await p.Call("machine.list");
        await p.TerminalEvent(82, Remote, "title", new { title = "ready" });
        await Machines(p, Machine()); await p.Fence();
        Assert.AreEqual(Remote, s.Terminals.Single().Address);
    }

    [TestMethod]
    public async Task UnboundAndOfflineAliasesHintOnceAfterCreditAndOnlyUnresolvedHintsFollowUp()
    {
        using var p = new Peer();
        await using var s = await OpenConnecting(p, p.Clock, [Machine(state: "needs_login")]);
        await p.Credit(9, await p.WriteDocumentEvent(81, new { name = "another" }, Alias));
        await p.Call("machine.list");
        await p.TerminalEvent(82, "ghost/t1", "title", new { title = "pending" });
        await p.TerminalEvent(83, "ghost/t2", "turn", new { turn = 1 });
        await p.Fence();
        await Machines(p, Machine());
        await p.Call("machine.list"); // ghost was not resolved by the first reply.
        await p.TerminalEvent(84, "ghost/t3", "status", new { });
        await Machines(p, Machine()); await p.Fence();
        await p.TerminalEvent(85, "ghost/t1", "created", Peer.Owned("ghost/t1"));
        await p.TerminalEvent(86, Remote, "title", new { });
        await p.Fence(); // No loop on repeated events from a permanently unknown alias.
        p.AdvancePoll(); await p.Call("machine.list");
        await p.TerminalEvent(87, "new/t1", "created", Peer.Owned("new/t1"));
        await Machines(p, Machine(), Machine("new", "added")); await p.Fence();
        Assert.AreEqual(new TerminalRef("added", "t1"), s.Terminals.Single().Target);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task ClosingWithScheduledOrPendingPollDoesNotWaitForMachines(bool pending)
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await OpenConnecting(p, clock, terminals: [Peer.Owned()]);
        await p.Attach(s, _ => { });
        if (pending) await ExpectMachinePoll(p, clock);
        var close = s.DisposeAsync(); await p.Expect(4, 2);
        if (pending) await Machines(p, Machine(state: "connecting"));
        clock.Advance(TimeSpan.FromSeconds(1)); // Cross the poll tick, not the two-second CLOSE deadline.
        await p.Write(4, 2, []); await close.AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        await p.ExpectEnd(); clock.Advance(TimeSpan.FromMinutes(1));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task DisconnectWithScheduledOrPendingPollCompletes(bool pending)
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await OpenConnecting(p, clock);
        if (pending) await ExpectMachinePoll(p, clock);
        p.Dispose(); Assert.AreEqual(EndKind.Disconnected, (await s.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        clock.Advance(TimeSpan.FromMinutes(1));
    }

    [TestMethod]
    [DataRow("", "t1")]
    [DataRow("core/other", "t1")]
    [DataRow("core\n", "t1")]
    [DataRow(Id, Remote)]
    [DataRow(Id, "t0")]
    [DataRow(Id, "t1l")]
    public void TerminalIdentityRequiresACoreIdAndABareLocalId(string machineId, string localId) =>
        Assert.Throws<ArgumentException>(() => new TerminalRef(machineId, localId));

    [TestMethod]
    public void OnlyHerdrCoreIdShapesAreReservedAsTerminalAddresses()
    {
        foreach (var id in new[] { "t1", "t19", "t1b", "t1z", "t65jk" })
        {
            Assert.IsTrue(LiveTerminal.IsAddress(id), id);
            Assert.IsTrue(LiveTerminal.IsAddress("studio/" + id), id);
            Assert.IsFalse(MachineDirectory.ValidAlias(id), id);
        }
        foreach (var alias in new[] { "t0", "tmp", "t1l", "t1a", "t3po" })
        {
            Assert.IsFalse(LiveTerminal.IsAddress(alias), alias);
            Assert.IsTrue(MachineDirectory.ValidAlias(alias), alias);
        }
        Assert.IsFalse(LiveTerminal.IsAddress("t1Z"));
    }

    [TestMethod]
    public async Task MachineListIncludesEmptyAndOffline_ButOnlyAvailableDirectTerminalsAreSelectable()
    {
        using var p = new Peer(); await using var s = await Open(p);
        Assert.AreEqual(4, s.Directory.Machines.Count); Assert.IsTrue(s.Directory.Machines[0].IsLocal);
        Assert.IsFalse(s.Directory.Machines.Single(m => m.Name == "away").Available);
        CollectionAssert.AreEquivalent(new[]{Local,Remote}, s.Terminals.Select(t => t.Address).ToArray());
        foreach (var invalid in new TerminalRef[] { new("absent", "t1"), new("ghost", "t1"), new(Id, "t99"), new("wrong-core", Local) })
            Assert.ThrowsExactly<CoreException>(() => s.Attach(invalid, 24, 80, _ => { }));
        Assert.AreEqual(new TerminalRef(Id, Local), s.Terminals.Single(t => t.Address == Remote).Target);
    }

    [TestMethod, DataRow(Remote,Id,true), DataRow(Local,Id,false), DataRow("another/t74",Id,false), DataRow(Remote,"replacement",false)]
    public async Task RelayedAttachPinsCoreIdAndRequiresFullQualifiedReply(string replyAddress, string refreshedId, bool valid)
    {
        using var p = new Peer(); await using var s = await Open(p);
        // Refreshing the machine directory can race a click on Attach. Replies may be interleaved.
        p.AdvancePoll();
        var lease = s.Attach(new(Id, Local), 26, 89, _ => { });
        lease.Input([65]); await p.Call("machine.list");
        var (id,q) = await p.Request("terminal.attach"); Assert.AreEqual(Id + "/" + Local, q.GetProperty("terminal").GetString());
        await Machines(p, Machine(id:refreshedId)); // even a matching alias can now refer to a different machine
        await p.Attached(id,address:replyAddress,auto:false);
        Assert.AreEqual(valid,await lease.Accepted.WaitAsync(TimeSpan.FromSeconds(4)));
        if (refreshedId != Id)
        {
            Assert.IsEmpty(await p.Expect(4, 2)); await p.Write(4, 2, []);
            Assert.IsTrue((await lease.Completion).IsLocalDetach); await p.Fence();
            return;
        }
        if (!valid) { Assert.AreEqual(EndKind.Disconnected,(await s.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind); await p.ExpectEnd(); return; }
        CollectionAssert.AreEqual(new byte[]{65},await p.Expect(4,0));
        lease.Input([27,91,99], synchronousReply:true); // older remote path: must still send DATA
        CollectionAssert.AreEqual(new byte[]{27,91,99},await p.Expect(4,0));
        await p.Write(4,0,"remote paint"u8.ToArray()); await p.Credit(4,12);
        await p.Detach(lease,4); await p.Fence();
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(true, true)]
    public async Task SimultaneousSwapKeepsTwinsAndTheirForeignChildrenWithTheirOriginalOwners(bool eventsFirst, bool interleaved)
    {
        using var p = new Peer();
        static object Twin(string alias, string owner) => new { address = alias + "/t1", state = "live", name = owner, labels = Peer.Labels };
        await using var s = await OpenConnecting(p, p.Clock, [Machine("a", "left"), Machine("b", "right")],
            terminals: [Twin("a", "left"), Twin("b", "right"), new { address = "t2", state = "live", parent = "a/t1" }]);
        void Check(string left, string right)
        {
            Assert.AreEqual(left + "/t1", s.Terminals.Single(t => t.Target.MachineId == "left" && t.Name == "left").Address);
            Assert.AreEqual(right + "/t1", s.Terminals.Single(t => t.Target.MachineId == "right" && t.Name == "right").Address);
            Assert.AreEqual("left", s.Directory.Backstage.Single().Origin.Id);
        }
        async Task Echo()
        {
            await p.TerminalEvent(81, "a/t1", "removed", null);
            if (eventsFirst) await p.Call("machine.list");
            if (interleaved) await p.TerminalEvent(82, "b/t1", "created", Twin("b", "left"));
            await p.TerminalEvent(83, "b/t1", "removed", null);
            await p.TerminalEvent(84, "a/t1", "created", Twin("a", "right"));
            if (!interleaved) await p.TerminalEvent(85, "b/t1", "created", Twin("b", "left"));
            await p.Fence();
        }
        if (eventsFirst) { await Echo(); Check("a", "b"); }
        else { p.AdvancePoll(); await p.Call("machine.list"); }
        await Machines(p, Machine("b", "left"), Machine("a", "right")); await p.Fence(); Check("b", "a");
        if (!eventsFirst) { await Echo(); Check("b", "a"); }
    }

    [TestMethod]
    public async Task ExitAtANewAliasBeforeConfirmationCannotResurrectTheOldMirror()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        await p.TerminalEvent(81, Remote, "removed", null); await p.Call("machine.list");
        await p.TerminalEvent(82, "office/t74", "created", Peer.Owned("office/t74"));
        await p.TerminalEvent(83, "office/t74", "finished", new { reason = "exited" });
        await Machines(p, Machine("office")); await p.Fence();
        Assert.IsEmpty(s.Terminals);
    }

    [TestMethod]
    public async Task AnAmbiguousMidSessionListingFailsClosed()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        p.AdvancePoll(); await p.Call("machine.list");
        await Machines(p, Machine(), Machine(Alias, "other"));
        Assert.AreEqual(EndKind.Disconnected, (await s.GatewayEnded.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        Assert.IsEmpty(s.Directory.Machines); Assert.IsEmpty(s.Terminals);
    }

    [TestMethod]
    public async Task AReplacementAliasDoesNotInheritThePreviousOwnersExpectedRemovalEcho()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        await p.PollRemote(Id, "office");
        p.AdvancePoll(); await p.Call("machine.list");
        await Machines(p, Machine("office"), Machine(Alias, "replacement")); await p.Fence();
        await p.TerminalEvent(81, Remote, "created", Peer.Owned(Remote));
        Assert.AreEqual(2, s.Terminals.Count);
        await p.TerminalEvent(82, Remote, "removed", null);
        await p.Call("machine.list"); await Machines(p, Machine("office"), Machine(Alias, "replacement")); await p.Fence();
        Assert.AreEqual(Id, s.Terminals.Single().Target.MachineId);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task AnOlderListingCannotConfirmARemovalOrMissingMirror(bool resync)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        p.AdvancePoll(); await p.Call("machine.list");
        if (resync) await p.Missed(81);
        else await p.TerminalEvent(81, Remote, "removed", null);
        await p.Fence(); Assert.AreEqual(Remote, s.Terminals.Single().Address);
        int changes = 0; s.CatalogChanged += () => changes++;
        await Machines(p, Machine()); await p.Call("machine.list"); await p.Fence();
        Assert.AreEqual(0, changes); Assert.AreEqual(Remote, s.Terminals.Single().Address);
        await Machines(p, Machine()); await p.Fence();
        Assert.AreEqual(1, changes); Assert.IsEmpty(s.Terminals);
    }

    [TestMethod]
    public async Task OfflineRefreshAndRemoteEventsDoNotRetargetTheLocalTwin()
    {
        using var p = new Peer(); await using var s = await Open(p);
        async Task Refresh(string state)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Notify() => changed.TrySetResult();
            s.CatalogChanged += Notify;
            try {
                p.AdvancePoll(); await p.Call("machine.list"); await Machines(p, Machine(state:state));
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(4));
            } finally { s.CatalogChanged -= Notify; }
        }
        // A local viewer does not freeze the remote picker or its machine.list subscription.
        var local = await p.Attach(s, _ => {});
        await Refresh("unreachable"); Assert.AreEqual(Local,s.Terminals.Single().Address);
        await Refresh("connected"); Assert.AreEqual(2,s.Terminals.Count);
        var evt = JsonSerializer.SerializeToUtf8Bytes(new { method="event", @params=new {seq=81, type="removed", terminal=Remote} });
        await p.Write(9,0,[..evt,10]); await p.Credit(9,evt.Length+1);
        Assert.AreEqual(2, s.Terminals.Count); // A rename can still follow this removal.
        await p.Call("machine.list"); await Machines(p, Machine()); await p.Fence();
        Assert.AreEqual(Local,s.Terminals.Single().Address);
        // Late close feedback still needs to distinguish the removed remote from its local twin.
        Assert.AreEqual(Remote, s.Directory.AddressOf(new(Id, Local)));
        Assert.AreEqual(Local, s.Directory.AddressOf(new(s.Identity.Id, Local)));
        local.Focus(true); CollectionAssert.AreEqual(new byte[]{1},await p.Expect(4,4));
        await p.Detach(local,4);
    }
}
