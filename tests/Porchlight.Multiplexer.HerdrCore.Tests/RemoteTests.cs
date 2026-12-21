using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class RemoteTests
{
    const string Alias = "studio", Id = "core-studio", Local = Peer.Address, Remote = Alias + "/" + Local;

    static async Task<CoreSession> Open(Peer p)
    {
        var open = p.Open();
        await p.Hello(machines: true);
        await p.ListMachines(Peer.Machine(), Peer.Machine("empty", "other"), Peer.Machine("away", "absent", "needs_login"));
        await p.Call("events.subscribe");
        await p.Reply(2, new { channel = 9, seq = 80, terminals = new[] { Peer.Owned(Local), Peer.Owned(Remote),
            Peer.Owned("away/t1"), Peer.Owned("ghost/t1"), Peer.Owned("studio/nested/t4") } });
        return await open;
    }

    static Task<CoreSession> OpenRoster(Peer p, object[]? machines = null, bool metadata = false, params object[] terminals) =>
        p.OpenSnapshot(terminals, docs: metadata, exec: metadata, save: metadata,
            machines: machines ?? [Peer.Machine(state: "connecting")]);

    static async Task ExpectMachinePoll(Peer p)
    {
        p.Clock.Advance(TimeSpan.FromMilliseconds(999)); await p.Fence();
        p.Clock.Advance(TimeSpan.FromMilliseconds(1)); await p.Call("machine.list");
    }

    [TestMethod]
    public async Task ConnectingRemoteLoadsItsSavedSpaceWhileAnotherKeepsDialingWithoutTerminalEvents()
    {
        using var p = new Peer();
        var dialing = Peer.Machine("away", "second", "connecting");
        await using var s = await OpenRoster(p, [Peer.Machine(state: "connecting"), dialing], metadata: true);
        var local = s.Directory.Machines.Single(m => m.IsLocal);
        var layout = Peer.Layout(Peer.Space("sp1", "/Saved"));
        await p.Reply(await p.ReadDocument(), layout); await p.Fence();
        Assert.AreEqual("Saved", s.Directory.SpacesFor(local).Single().DisplayName);
        Assert.AreEqual("connecting", s.Directory.Machines.Single(m => m.Id == Id).State);

        await ExpectMachinePoll(p); await p.ReplyMachines(Peer.Machine(), dialing);
        int id = await p.ReadDocument(Id);
        await p.Reply(id, layout); await p.Fence();
        var remote = s.Directory.Machines.Single(m => m.Id == Id);
        Assert.IsTrue(remote.Available);
        Assert.AreEqual("Saved", s.Directory.SpacesFor(remote).Single().DisplayName);
        await ExpectMachinePoll(p); await p.ReplyMachines(Peer.Machine(), Peer.Machine("away", "second", "needs_login"));
        await p.Fence(); Assert.AreEqual("needs_login", s.Directory.Machines.Single(m => m.Id == "second").State);
        p.Clock.Advance(TimeSpan.FromSeconds(9)); await p.Fence();
    }

    [TestMethod]
    public async Task EmptyRosterTracksIdleMembershipAndReloadsOnlyReconnectedLayoutsOnMissed()
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p, [], metadata: true);
        await p.ReplyLayout(); await p.Fence();
        p.AdvancePoll(); await p.ListMachines(Peer.Machine());
        int read = await p.ReadDocument(Id);
        await p.Reply(read, Peer.Layout(Peer.Space("saved", "/Saved"))); await p.Fence();
        var remote = s.Directory.FindMachine(Id)!;
        await p.PollRemote(Id, "office");
        Assert.AreEqual("office", s.Directory.FindMachine(Id)!.Name);
        Assert.AreEqual("Saved", s.Directory.SpacesFor(remote).Single().DisplayName);
        await p.PollRemote(Id, "office", "connecting");
        Assert.IsEmpty(s.Directory.SpacesFor(remote));
        await ExpectMachinePoll(p); await p.ReplyMachines(Peer.Machine("office", state: "needs_login")); await p.Fence();
        int missed = await p.WriteMissed(81, Peer.Target("office/t2"));
        await p.Reply(await p.ReadDocument(), Peer.Layout()); // missed also invalidates Local.
        await p.Credit(9, missed); await p.ListMachines(Peer.Machine("office"));
        await p.Reply(await p.ReadDocument(Id), Peer.Layout(Peer.Space("saved", "/Updated", "t2"))); await p.Fence();
        Assert.AreEqual("Updated", s.Directory.Terminals.Single().Space.DisplayName);
        await p.TerminalEvent(82, "office/t2", "removed", null);
        await p.ListMachines(); await p.Fence();
        Assert.IsEmpty(s.Directory.Terminals); Assert.IsNull(s.Directory.FindMachine(Id));
        await p.PollRemote(Id, "empty", "unreachable");
        p.AdvancePoll(); await p.ListMachines(); await p.Fence();
        Assert.IsTrue(s.Directory.Machines.Single().IsLocal);
    }

    [TestMethod]
    public async Task SlowRemoteDoesNotReloadLocalMetadataAndAdoptsItsBufferedTerminalOnlyAfterRead()
    {
        using var p = new Peer();
        var local = new { address = Local, state = "live", cwd = "/repo/src" };
        var remote = new { address = Remote, state = "live", labels = new Dictionary<string, string> { ["porchlight.space"] = "sp1" } };
        var s = await OpenRoster(p, metadata: true, terminals: [local]);
        await using var mux = new HerdrCoreMultiplexer(s);
        await p.ReplyLayout(Peer.Space("sp1", "", Local));
        await p.Reply((await p.Request("machine.exec")).Id, new { code = 0, stdout = Convert.ToBase64String("/repo\nmain\n"u8) });
        await p.Fence(); Assert.AreEqual("repo", s.Directory.Terminals.Single().Space.DisplayName);
        int changes = 0; mux.SnapshotChanged += () => Interlocked.Increment(ref changes);

        await ExpectMachinePoll(p);
        p.Clock.Advance(TimeSpan.FromMinutes(2)); await p.Fence();
        await p.ReplyMachines(Peer.Machine(state: "connecting")); await p.Fence();
        Assert.AreEqual(0, changes);
        await ExpectMachinePoll(p);
        p.Clock.Advance(TimeSpan.FromMinutes(2)); await p.Fence(); // No overlapping list.
        byte[] created = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new {
            seq = 81, type = "created", terminal = Remote, data = remote } }), 10];
        await p.Write(9, 0, created); await p.Credit(9, created.Length);
        Assert.AreEqual(Local, s.Directory.Terminals.Single().Address); // Remote arrival preceded the route becoming visible.
        changes = 0;
        await p.ReplyMachines(Peer.Machine());
        int read = await p.ReadDocument(Id);
        await p.Fence(); // Neither a remote write before its read, nor a redundant Local lookup.
        Assert.AreEqual(1, changes); Assert.AreEqual("repo", s.Directory.Terminals.Single(t => t.Address == Local).Space.DisplayName);
        Assert.IsTrue(s.Directory.AwaitingLayout(s.Directory.Machines.Single(m => !m.IsLocal)));
        await p.Reply(read, new { version = 7, value = new { schema = 1, spaces = new[] { Peer.Space("sp1", "/Studio") } } });
        var (save, write) = await p.Request("doc.set"); Assert.AreEqual(Id, write.GetProperty("on").GetString());
        Assert.AreEqual(7, write.GetProperty("version").GetInt32());
        await p.Reply(save, new { version = 8 }); await p.Fence();
        Assert.AreEqual("Studio", s.Directory.Terminals.Single(t => t.Address == Remote).Space.DisplayName);
    }

    [TestMethod, DataRow("needs_login"), DataRow("needs_update"), DataRow("unreachable"), DataRow("unavailable")]
    public async Task ConnectingRemoteSlowsToSilentSteadyChecksOnSettledError(string state)
    {
        using var p = new Peer();
        var s = await OpenRoster(p);
        await using var mux = new HerdrCoreMultiplexer(s);
        await ExpectMachinePoll(p);
        await p.ReplyMachines(Peer.Machine(state: state)); await p.Fence();
        Assert.AreEqual(state, s.Directory.Machines.Single(m => !m.IsLocal).State);
        int changes = 0; mux.SnapshotChanged += () => changes++;
        p.Clock.Advance(TimeSpan.FromMilliseconds(9999)); await p.Fence();
        p.Clock.Advance(TimeSpan.FromMilliseconds(1)); await p.ListMachines(Peer.Machine(state: state)); await p.Fence();
        Assert.AreEqual(0, changes);
    }

    [TestMethod]
    public async Task OfflineGuidanceUsesTheCurrentAliasAndOnlyKnownStates()
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p);
        string? Guidance() => s.Directory.FindMachine(Id)!.OfflineGuidance;
        StringAssert.Contains(Guidance(), "Connecting to studio");
        await p.PollRemote(Id, "office", "needs_login");
        StringAssert.Contains(Guidance(), "hc machine login office");
        await p.PollRemote(Id, "office", "needs_update");
        StringAssert.Contains(Guidance(), "Update herdr-core on office");
        await p.PollRemote(Id, "office", "unreachable");
        StringAssert.Contains(Guidance(), "hc machine ls");
        await p.PollRemote(Id, "office", "raw gateway detail");
        Assert.AreEqual("office is unavailable. Check its status with hc machine ls.", Guidance());
        await p.PollRemote(Id, "office");
        Assert.IsNull(Guidance());
    }

    [TestMethod]
    public async Task AResyncAtThePolledSequenceNeedsANewerListingToSettleMissingMirrors()
    {
        using var p = new Peer();
        var offline = Peer.Machine("away", "second", "unreachable");
        await using var s = await OpenRoster(p, [Peer.Machine(), offline], terminals: [Peer.Owned(Remote)]);
        p.AdvancePoll(); await p.Call("machine.list");
        await p.Missed(80, Peer.Owned("away/t1")); await p.Fence();
        await p.ReplyMachines(Peer.Machine(), offline); await p.Call("machine.list"); await p.Fence();
        Assert.AreEqual(Remote, s.Directory.Terminals.Single().Address);
        await p.ReplyMachines(Peer.Machine(), Peer.Machine("away", "second")); await p.Fence();
        Assert.AreEqual("away/t1", s.Directory.Terminals.Single().Address);
    }

    [TestMethod]
    public async Task AnOfflineAliasHintDuringAPollGetsOneChanceToResolve()
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p, [Peer.Machine(state: "unreachable")]);
        p.AdvancePoll(); await p.Call("machine.list");
        await p.TerminalEvent(81, Remote, "created", Peer.Owned(Remote));
        await p.ReplyMachines(Peer.Machine(state: "unreachable")); await p.Call("machine.list");
        await p.TerminalEvent(82, Remote, "title", new { title = "ready" });
        await p.ReplyMachines(Peer.Machine()); await p.Fence();
        Assert.AreEqual(Remote, s.Directory.Terminals.Single().Address);
    }

    [TestMethod]
    public async Task UnboundAndOfflineAliasesHintOnceAfterCreditAndOnlyUnresolvedHintsFollowUp()
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p, [Peer.Machine(state: "needs_login")]);
        await p.Credit(9, await p.WriteDocumentEvent(81, new { name = "another" }, Alias));
        await p.Call("machine.list");
        await p.TerminalEvent(82, "ghost/t1", "title", new { title = "pending" });
        await p.TerminalEvent(83, "ghost/t2", "turn", new { turn = 1 });
        await p.Fence();
        await p.ReplyMachines(Peer.Machine());
        await p.Call("machine.list"); // ghost was not resolved by the first reply.
        await p.TerminalEvent(84, "ghost/t3", "status", new { });
        await p.ReplyMachines(Peer.Machine()); await p.Fence();
        await p.TerminalEvent(85, "ghost/t1", "created", Peer.Owned("ghost/t1"));
        await p.TerminalEvent(86, Remote, "title", new { });
        await p.Fence(); // No loop on repeated events from a permanently unknown alias.
        p.AdvancePoll(); await p.Call("machine.list");
        await p.TerminalEvent(87, "new/t1", "created", Peer.Owned("new/t1"));
        await p.ReplyMachines(Peer.Machine(), Peer.Machine("new", "added")); await p.Fence();
        Assert.AreEqual(new TerminalRef("added", "t1"), s.Directory.Terminals.Single().Target);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task ClosingWithScheduledOrPendingPollDoesNotWaitForMachines(bool pending)
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p, terminals: [Peer.Owned()]);
        await using var mux = new HerdrCoreMultiplexer(s);
        await p.Attach(mux);
        if (pending) await ExpectMachinePoll(p);
        var close = s.DisposeAsync(); await p.Expect(4, 2);
        if (pending) await p.ReplyMachines(Peer.Machine(state: "connecting"));
        p.Clock.Advance(TimeSpan.FromSeconds(1)); // Cross the poll tick, not the two-second CLOSE deadline.
        await p.Write(4, 2, []); await close.AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        await p.ExpectEnd(); p.Clock.Advance(TimeSpan.FromMinutes(1));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task DisconnectWithScheduledOrPendingPollCompletes(bool pending)
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p);
        if (pending) await ExpectMachinePoll(p);
        p.Dispose(); Assert.AreEqual(EndKind.Disconnected, (await s.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        p.Clock.Advance(TimeSpan.FromMinutes(1));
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
        CollectionAssert.AreEquivalent(new[]{Local,Remote}, s.Directory.Terminals.Select(t => t.Address).ToArray());
        await using var mux = new HerdrCoreMultiplexer(s);
        foreach (var invalid in new[] { "session/absent/t1", "session/ghost/t1", $"session/{Id}/t99", $"session/wrong-core/{Local}" })
        {
            var lease = mux.Attach(new(invalid), new(24, 80), new TestOutput());
            Assert.IsFalse(await lease.Ready);
            Assert.AreEqual(invalid == "session/absent/t1" ? AttachmentEndKind.Detached : AttachmentEndKind.Unavailable,
                (await lease.Completion).Kind);
        }
        Assert.AreEqual(new TerminalRef(Id, Local), s.Directory.Terminals.Single(t => t.Address == Remote).Target);
    }

    [TestMethod, DataRow(Remote,Id,true), DataRow(Local,Id,false), DataRow("another/t74",Id,false), DataRow(Remote,"replacement",false)]
    public async Task RelayedAttachPinsCoreIdAndRequiresFullQualifiedReply(string replyAddress, string refreshedId, bool valid)
    {
        using var p = new Peer(); await using var s = await Open(p);
        // Refreshing the machine directory can race a click on Attach. Replies may be interleaved.
        p.AdvancePoll();
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = mux.Attach(mux.SessionId(Remote), new(26, 89), new TestOutput());
        lease.SendInput([65]); await p.Call("machine.list");
        var (id,q) = await p.Request("terminal.attach"); Assert.AreEqual(Id + "/" + Local, q.GetProperty("terminal").GetString());
        await p.ReplyMachines(Peer.Machine(id: refreshedId)); // even a matching alias can now refer to a different machine
        await p.Attached(id,address:replyAddress,auto:false);
        Assert.AreEqual(valid,await lease.Ready.WaitAsync(TimeSpan.FromSeconds(4)));
        if (refreshedId != Id)
        {
            Assert.IsEmpty(await p.Expect(4, 2)); await p.Write(4, 2, []);
            Assert.AreEqual(AttachmentEndKind.Detached, (await lease.Completion).Kind); await p.Fence();
            return;
        }
        if (!valid) { Assert.AreEqual(EndKind.Disconnected,(await s.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind); await p.ExpectEnd(); return; }
        CollectionAssert.AreEqual(new byte[]{65},await p.Expect(4,0));
        lease.SendAutomaticReply([27,91,99]); // older remote path: must still send DATA
        CollectionAssert.AreEqual(new byte[]{27,91,99},await p.Expect(4,0));
        await p.Write(4,0,"remote paint"u8.ToArray()); await p.Credit(4,12);
        await p.Detach(lease,4); await p.Fence();
    }

    static object Twin(string alias, string name) => new { address = alias + "/t1", state = "live", name, labels = Peer.Labels };

    [TestMethod, DataRow(false, true), DataRow(true, true), DataRow(true, false)]
    public async Task IdQualifiedExitDuringASwapOnlyEndsTheMatchingTwin(bool exitLeft, bool leftSeen)
    {
        using var p = new Peer();
        var rightTwin = Twin("b", "original right");
        await using var s = await OpenRoster(p, [Peer.Machine("a", "left"), Peer.Machine("b", "right")],
            terminals: leftSeen ? [Twin("a", "original left"), rightTwin] : [rightTwin]);
        await p.TerminalEvent(81, "a/t1", "removed", null);
        await p.Call("machine.list");
        await p.TerminalEvent(82, "b/t1", "removed", null);
        await p.TerminalEvent(83, "a/t1", "created", Twin("a", "new right"));
        await p.TerminalEvent(84, "b/t1", "created", Twin("b", "new left"));
        if (exitLeft) await p.TerminalEvent(85, "left/t1", "finished", new { reason = "exited" });
        Assert.AreEqual(exitLeft ? 1 : 2, s.Directory.Terminals.Count);
        Assert.AreEqual("original right", s.Directory.Terminals.Single(t => t.Address == "b/t1").Name);

        object[] swapped = [Peer.Machine("b", "left"), Peer.Machine("a", "right")];
        await p.ReplyMachines(swapped); await p.Fence();
        void Check()
        {
            var tabs = s.Directory.Terminals;
            Assert.AreEqual(exitLeft ? 1 : 2, tabs.Count);
            var right = tabs.Single(t => t.Target == new TerminalRef("right", "t1"));
            Assert.AreEqual("a/t1", right.Address);
            Assert.AreEqual("new right", right.Name);
            if (!exitLeft) Assert.AreEqual("new left", tabs.Single(t => t.Address == "b/t1").Name);
        }
        Check();
        for (int i = 0; i < 2; i++)
        {
            p.AdvancePoll(); await p.ListMachines(swapped); await p.Fence();
            Check();
        }
    }

    [TestMethod, DataRow(Alias, false), DataRow(Alias, true), DataRow("office", false), DataRow("office", true)]
    public async Task ConfirmingAnAliasOnlyReleasesArrivalsAfterTheExit(string alias, bool restart)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Twin(Alias, "original")], docs: false, remote: true);
        await p.TerminalEvent(81, "studio/t1", "removed", null);
        await p.Call("machine.list");
        await p.TerminalEvent(82, alias + "/t1", "created", Twin(alias, "before exit"));
        await p.TerminalEvent(83, "core-studio/t1", "finished", new { reason = "exited" });
        if (restart) await p.TerminalEvent(84, alias + "/t1", "restarted", Twin(alias, "after exit"));
        await p.ReplyMachines(Peer.Machine(alias)); await p.Fence();
        if (restart) Assert.AreEqual("after exit", s.Directory.Terminals.Single().Name);
        else Assert.IsEmpty(s.Directory.Terminals);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(true, true)]
    public async Task SimultaneousSwapKeepsTwinsAndTheirForeignChildrenWithTheirOriginalOwners(bool eventsFirst, bool interleaved)
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p, [Peer.Machine("a", "left"), Peer.Machine("b", "right")],
            terminals: [Twin("a", "left"), Twin("b", "right"), new { address = "t2", state = "live", parent = "a/t1" }]);
        void Check(string left, string right)
        {
            Assert.AreEqual(left + "/t1", s.Directory.Terminals.Single(t => t.Target.MachineId == "left" && t.Name == "left").Address);
            Assert.AreEqual(right + "/t1", s.Directory.Terminals.Single(t => t.Target.MachineId == "right" && t.Name == "right").Address);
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
        await p.ReplyMachines(Peer.Machine("b", "left"), Peer.Machine("a", "right")); await p.Fence(); Check("b", "a");
        if (!eventsFirst) { await Echo(); Check("b", "a"); }
    }

    [TestMethod]
    public async Task APostConfirmationRootAndItsChildrenMoveOnceInAnEventsFirstSwap()
    {
        using var p = new Peer();
        await using var s = await OpenRoster(p, [Peer.Machine("a", "left"), Peer.Machine("b", "right")]);
        await p.TerminalEvent(81, "a/t5", "created", Peer.Owned("a/t5"));
        await p.TerminalEvent(82, "a/t1", "created", Peer.Owned("a/t1"));
        await p.TerminalEvent(83, "t3", "created", new { address = "t3", parent = "a/t5", state = "live" });
        await p.TerminalEvent(84, "a/t5", "removed", null); await p.Call("machine.list");
        await p.TerminalEvent(85, "a/t1", "removed", null);
        await p.TerminalEvent(86, "b/t1", "created", Peer.Owned("b/t1"));
        await p.TerminalEvent(87, "b/t5", "created", Peer.Owned("b/t5"));
        await p.ReplyMachines(Peer.Machine("b", "left"), Peer.Machine("a", "right")); await p.Fence();
        CollectionAssert.AreEqual(new[] { "b/t5", "b/t1" }, s.Directory.Terminals.Select(t => t.Address).ToArray());
        Assert.AreEqual("work", s.Directory.Terminals[0].Space.Id);
        Assert.AreEqual(new TerminalRef("left", "t5"), s.Directory.Backstage.Single().Root?.Target);
        p.AdvancePoll(); await p.ListMachines(Peer.Machine("b", "left"), Peer.Machine("a", "right")); await p.Fence();
        Assert.IsTrue(s.Directory.Terminals.All(t => t.Target.MachineId == "left"));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task ARemovedMirrorCannotSurviveRenameWithoutAnEcho(bool resync)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        if (resync) await p.Missed(81);
        else await p.TerminalEvent(81, Remote, "removed", null);
        await p.ListMachines(Peer.Machine("office")); await p.Fence();
        if (resync) Assert.IsEmpty(s.Directory.Terminals);
        else
        {
            Assert.AreEqual("office/t74", s.Directory.Terminals.Single().Address);
            await p.TerminalEvent(82, "ghost/t1", "title", new { });
            await p.ListMachines(Peer.Machine("office")); await p.Fence();
            p.Clock.Advance(TimeSpan.FromMilliseconds(9999)); await p.Fence();
            Assert.AreEqual("office/t74", s.Directory.Terminals.Single().Address);
            p.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await p.ListMachines(Peer.Machine("office")); await p.Fence();
            Assert.IsEmpty(s.Directory.Terminals);
        }
    }

    [TestMethod]
    public async Task ExitAtANewAliasBeforeConfirmationCannotResurrectTheOldMirror()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        await p.TerminalEvent(81, Remote, "removed", null); await p.Call("machine.list");
        await p.TerminalEvent(82, "office/t74", "created", Peer.Owned("office/t74"));
        await p.TerminalEvent(83, "office/t74", "finished", new { reason = "exited" });
        await p.ReplyMachines(Peer.Machine("office")); await p.Fence();
        Assert.IsEmpty(s.Directory.Terminals);
    }

    [TestMethod]
    public async Task AnAmbiguousMidSessionListingFailsClosed()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        p.AdvancePoll(); await p.ListMachines(Peer.Machine(), Peer.Machine(Alias, "other"));
        Assert.AreEqual(EndKind.Disconnected, (await s.GatewayEnded.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        Assert.IsEmpty(s.Directory.Machines); Assert.IsEmpty(s.Directory.Terminals);
    }

    [TestMethod]
    public async Task AReplacementAliasDoesNotInheritThePreviousOwnersExpectedRemovalEcho()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        await p.PollRemote(Id, "office");
        p.AdvancePoll(); await p.ListMachines(Peer.Machine("office"), Peer.Machine(Alias, "replacement")); await p.Fence();
        await p.TerminalEvent(81, Remote, "created", Peer.Owned(Remote));
        Assert.AreEqual(2, s.Directory.Terminals.Count);
        await p.TerminalEvent(82, Remote, "removed", null);
        await p.ListMachines(Peer.Machine("office"), Peer.Machine(Alias, "replacement")); await p.Fence();
        Assert.AreEqual(Id, s.Directory.Terminals.Single().Target.MachineId);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task AnOlderListingCannotConfirmARemovalOrMissingMirror(bool resync)
    {
        using var p = new Peer();
        var s = await p.OpenSnapshot([Peer.Owned(Remote)], docs: false, remote: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        p.AdvancePoll(); await p.Call("machine.list");
        if (resync) await p.Missed(81);
        else await p.TerminalEvent(81, Remote, "removed", null);
        await p.Fence(); Assert.AreEqual(Remote, s.Directory.Terminals.Single().Address);
        int changes = 0; mux.SnapshotChanged += () => changes++;
        await p.ReplyMachines(Peer.Machine()); await p.Call("machine.list"); await p.Fence();
        Assert.AreEqual(0, changes); Assert.AreEqual(Remote, s.Directory.Terminals.Single().Address);
        await p.ReplyMachines(Peer.Machine()); await p.Fence();
        Assert.AreEqual(1, changes); Assert.IsEmpty(s.Directory.Terminals);
    }

    [TestMethod]
    public async Task OfflineRefreshAndRemoteEventsDoNotRetargetTheLocalTwin()
    {
        using var p = new Peer();
        var s = await Open(p);
        await using var mux = new HerdrCoreMultiplexer(s);
        var changes = mux.Observe();
        async Task Refresh(string state)
        {
            p.AdvancePoll(); await p.ListMachines(Peer.Machine(state: state));
            await changes();
        }
        // A local viewer does not freeze the remote picker or its machine.list subscription.
        var local = await p.Attach(mux);
        await Refresh("unreachable"); Assert.AreEqual(Local,s.Directory.Terminals.Single().Address);
        await Refresh("connected"); Assert.AreEqual(2,s.Directory.Terminals.Count);
        var evt = JsonSerializer.SerializeToUtf8Bytes(new { method="event", @params=new {seq=81, type="removed", terminal=Remote} });
        await p.Write(9,0,[..evt,10]); await p.Credit(9,evt.Length+1);
        Assert.AreEqual(2, s.Directory.Terminals.Count); // A rename can still follow this removal.
        await p.ListMachines(Peer.Machine()); await p.Fence();
        var directory = s.Directory;
        Assert.AreEqual(Local, directory.Terminals.Single().Address);
        // Late close feedback still needs to distinguish the removed remote from its local twin.
        var localMachine = directory.Machines.Single(m => m.IsLocal);
        Assert.AreEqual(Remote, directory.AddressOf(new(Id, Local)));
        Assert.AreEqual(Local, directory.AddressOf(new(localMachine.Id, Local)));
        local.Focus(true); CollectionAssert.AreEqual(new byte[]{1},await p.Expect(4,4));
        await p.Detach(local,4);
    }
}
