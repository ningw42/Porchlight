using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.Core.Tests;

[TestClass]
public class LayoutReconciliationTests
{
    static async Task<int> Probe(Peer p, string terminal)
    {
        var (id, args) = await p.Request("terminal.get");
        Assert.AreEqual(terminal, args.GetProperty("terminal").GetString());
        Assert.AreEqual(1, args.EnumerateObject().Count());
        return id;
    }

    static async Task<int> Save(Peer p, int version, object[] spaces, string? on = null)
    {
        var (id, args) = await p.Request("doc.set");
        Peer.CheckDocument(args, on);
        Assert.AreEqual(version, args.GetProperty("version").GetInt32());
        var actual = args.GetProperty("value").GetProperty("spaces");
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(spaces), actual), actual.GetRawText());
        return id;
    }

    [TestMethod]
    public async Task RecoveringProbePublishesRetentionAndCancelsTheSelectedSpaceHandoff()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("t1"), Peer.Target("t2")], docs: true, save: true, terminalGet: true);
        await p.ReplyLayout(Peer.Space("work", "", "t1"), Peer.Space("other", "", "t2"));
        await p.Fence();
        await using var mux = new HerdrCoreMultiplexer(s);
        using var window = new WorkspaceSelection(mux, p.Clock, () => { });
        var selected = Assert.IsInstanceOfType<ViewerTransition.Select>(window.Refresh().Viewer);
        var work = window.Space!.Value;
        Assert.AreEqual(mux.SessionId("t1"), selected.Pane);
        window.AttachmentEnded(selected.Token, new(AttachmentEndKind.Exited, "Program exited."), true);
        int bytes = await p.WriteTerminalEvent(81, "t1", "lost", null);
        int probe = await Probe(p, "t1"); await p.Credit(9, bytes);
        var checking = window.Refresh().Snapshot.FindSpace(work)!;
        Assert.IsTrue(checking.Settling);
        Assert.AreEqual(work, window.Space);
        Assert.IsNull(window.Tab);

        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mux.SnapshotChanged += () => published.TrySetResult();
        await p.Reply(probe, new { reason = "holder_lost", keep = true });
        await p.Fence();
        await published.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var retained = window.Refresh().Snapshot.FindSpace(work)!;
        Assert.IsFalse(retained.Settling);
        Assert.IsEmpty(retained.Tabs);
        Assert.IsTrue(checking.Settling);
        Assert.AreEqual(work, window.Space);
        Assert.IsNull(window.Focus);
    }

    [TestMethod]
    public async Task DuplicateLivePlacementKeepsAnEmptySpaceOutOfPendingPrunes()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("t1"), Peer.Target("t2")], docs: true, save: true, terminalGet: true);
        var first = Peer.Space("first", "", "t1");
        await p.ReplyLayout(first, Peer.Space("work", "", "t1", "t2"));
        await p.Fence();
        int bytes = await p.WriteTerminalEvent(81, "t2", "finished", null);
        int probe = await Probe(p, "t2"); await p.Credit(9, bytes);
        var machine = s.Directory.Machines.Single();
        Assert.IsEmpty(s.Directory.TerminalsIn(machine, s.Directory.SpacesFor(machine).Last()));
        Assert.IsEmpty(s.Directory.PendingPrunes);
        await p.Reply(probe, new { reason = "exited" });
        await Save(p, 1, [first, Peer.Space("work", "", "t1")]);
        await p.Fence();
        Assert.IsEmpty(s.Directory.PendingPrunes);
    }

    [TestMethod]
    public async Task SavedChildrenCannotKeepASpaceOrOverrideTheirExitedOriginsLastSavedPlacement()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            new { address = "t1", state = "finished", labels = Peer.Labels },
            new { address = "t2", state = "live", labels = Peer.Labels, parent = "t1" },
            Peer.Target("t3"), new { address = "t4", state = "live", parent = "t9", labels = Peer.Labels }
        ], docs: true, save: true);
        var saved = Peer.Space("saved", "/Saved", "t1", "t3");
        await p.ReplyLayout(saved, Peer.Space("work", "/Stale", "t2", "t4"));
        await p.Reply(await Save(p, 1, [saved]), new { version = 2 });
        await p.Fence();
        Assert.AreEqual("saved", s.Directory.SpacesFor(s.Directory.Machines.Single()).Single().Id);
        Assert.IsNull(s.Directory.Backstage.Single().Root);
        Assert.AreEqual("saved", s.Directory.Backstage.Single().Space?.Id);
        await p.Reply(await p.ChangedDocument(81), Peer.Layout(Peer.Space("saved", "/Saved", "t3")));
        await p.Fence();
        Assert.AreEqual("saved", s.Directory.Backstage.Single().Space?.Id);
    }

    [TestMethod]
    public async Task OnlyDirectTabsAreSavedAndTheirLastExitPrunesEvenWithLiveDescendants()
    {
        using var p = new Peer();
        object Child(string address) => new { address, state = "live", parent = "t8", cwd = "/Child" };
        await using var s = await p.OpenSnapshot([Child("t2"),
            new { address = "t8", state = "live", labels = Peer.Labels, cwd = "/Project" }, Peer.Owned("t9")],
            docs: true, save: true, terminalGet: true);
        await p.ReplyLayout();
        int save = await Save(p, 1, [Peer.Space("work", "/Project", "t8", "t9")]);
        await p.Reply(save, new { version = 2 });
        await p.TerminalEvent(81, "t1", "created", Child("t1"));
        var local = s.Directory.Machines.Single();
        var space = s.Directory.SpacesFor(local).Single();
        Assert.AreEqual("Project", space.DisplayName);
        CollectionAssert.AreEqual(new[] { "t8", "t9" }, s.Directory.TerminalsIn(local, space).Select(t => t.Address).ToArray());

        CollectionAssert.AreEqual(new[] { "t2", "t1" }, s.Directory.Backstage.Select(t => t.Address).ToArray());
        int seq = 81, version = 2;
        async Task End(string address, params object[] remaining)
        {
            int bytes = await p.WriteTerminalEvent(++seq, address, "finished", null);
            int probe = await Probe(p, address); await p.Credit(9, bytes);
            await p.Reply(probe, new { reason = "exited" });
            int write = await Save(p, version, remaining);
            await p.Reply(write, new { version = ++version });
            await p.Fence();
        }
        await End("t9", Peer.Space("work", "/Project", "t8"));
        await End("t8");
        Assert.IsTrue(s.Directory.Backstage.Count == 2 && s.Directory.Backstage.All(t => t.Root == null && t.Space == null));
        Assert.IsEmpty(s.Directory.SpacesFor(local));
        Assert.IsEmpty(s.Terminals);
    }

    [TestMethod]
    [DataRow("live"), DataRow("holder_lost"), DataRow("server_stop"), DataRow("host_shutdown")]
    [DataRow("signaled"), DataRow("stopped_by_restart"), DataRow("spawn_pending"), DataRow(null)]
    [DataRow("unknown"), DataRow("unavailable"), DataRow("machine_unknown")]
    public async Task RecoveringAndOfflineTabsStayInOrderWithoutPollingAcrossRoutes(string? outcome)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("t1"), Peer.Target("studio/t3")],
            docs: true, remote: true, save: true, terminalGet: true);
        int local = await p.ReadDocument(), remote = await p.ReadDocument(Peer.Studio);
        await p.Reply(remote, Peer.Layout(Peer.Space("work", "/saved", "t1", "t2", "t3")));
        int first = await Probe(p, Peer.Studio + "/t1"), second = await Probe(p, Peer.Studio + "/t2");
        await p.Reply(local, Peer.Layout(Peer.Space("work", "/here", "t1"))); await p.Fence(); // Still in flight.
        if (outcome is "unavailable" or "machine_unknown") await p.Refuse(first, outcome);
        else await p.Reply(first, new { state = outcome == "live" ? "live" : "finished", keep = true,
            reason = outcome == "live" ? null : outcome });
        await p.Reply(second, new { reason = "exited" });
        var kept = Peer.Space("work", "/saved", "t1", "t3");
        int save = await Save(p, 1, [kept], Peer.Studio);
        await p.Reply(save, new { version = 2 });
        await p.TerminalEvent(81, "t1", "foreground", new { cwd = "/elsewhere" });
        await p.Fence(); // Neither a save ack nor Local activity restarts remote checks.
        await p.Reply(await p.ChangedDocument(82, remote: true), new { version = 3, value = new { schema = 1, spaces = new[] { kept } } });
        await p.Refuse(await Probe(p, Peer.Studio + "/t1")); await p.Fence();
        Assert.IsNull(s.Directory.LayoutWarning);
    }

    [TestMethod]
    public async Task ConflictReplaysPrunesAndAppendsButNeverPrunesAReturningLiveTab()
    {
        using var p = new Peer();
        var labels = new Dictionary<string, string> { ["porchlight.space"] = "work" };
        await using var s = await p.OpenSnapshot([new { address = "t3", state = "live", labels }],
            docs: true, save: true, terminalGet: true);
        await p.ReplyLayout(Peer.Space("work", "/old"), Peer.Space("empty", "/delete"), Peer.Space("gone", "", "t1", "t2"));
        int first = await Probe(p, "t1"), second = await Probe(p, "t2");
        int initial = await Save(p, 1, [Peer.Space("work", "/old", "t3"), Peer.Space("gone", "", "t1", "t2")]);
        await p.Reply(first, new { reason = "exited" }); await p.Refuse(second, "not_found"); await p.Fence();
        await p.Reply(initial, new { version = 2 });
        int prune = await Save(p, 2, [Peer.Space("work", "/old", "t3")]);
        await p.TerminalEvent(81, "t2", "restarted", Peer.Target("t2"));
        await p.Refuse(prune, "conflict");
        var winner = new { schema = 1, spaces = new[] { Peer.Space("gone", "", "t1"),
            Peer.Space("work", "/winner", "t2", "t1", "t4") } };
        await p.Reply(await p.ReadDocument(), new { version = 3, value = winner });
        await p.Refuse(await Probe(p, "t4"));
        int replay = await Save(p, 3, [Peer.Space("work", "/winner", "t2", "t4", "t3")]);
        await p.Reply(replay, new { version = 4 }); await p.Fence();
        CollectionAssert.AreEqual(new[] { "t2", "t3" }, s.Terminals.Select(t => t.Address).ToArray());
        Assert.IsNull(s.Directory.LayoutWarning);
    }

    [TestMethod]
    public async Task AcknowledgedLaunchProtectsOnlyItsOwnAddressUntilPlacement()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([], docs: true, remote: true, save: true, run: true, terminalGet: true);
        int local = await p.ReadDocument(), remote = await p.ReadDocument(Peer.Studio);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var launch = mux.CreateSpaceAsync(mux.CurrentSnapshot.Machines.Single(m => !m.IsLocal).Id);
        var (run, args) = await p.Request("terminal.run");
        var space = args.GetProperty("labels").GetProperty("porchlight.space").GetString()!;
        await p.Reply(run, new { address = "studio/t1" });
        await p.Reply(remote, Peer.Layout(Peer.Space(space, "", "t1", "t2")));
        await p.Refuse(await Probe(p, Peer.Studio + "/t2"));
        await p.Reply(local, Peer.Layout(Peer.Space("local", "", "t1")));
        await p.Refuse(await Probe(p, "t1")); await p.Fence();
        Assert.IsFalse(launch.IsCompleted);
        int bytes = await p.WriteTerminalEvent(81, "studio/t1", "created", Peer.Target("studio/t1"));
        int retry = await Probe(p, Peer.Studio + "/t2"); await p.Credit(9, bytes);
        Assert.AreEqual(new CreateResult.Created(new($"{Peer.Studio}/{space}"), new("tab/core-studio/t1")),
            await launch.WaitAsync(TimeSpan.FromSeconds(4)));
        bytes = await p.WriteTerminalEvent(82, "studio/t1", "finished", new { reason = "killed" });
        int check = await Probe(p, Peer.Studio + "/t1"); await p.Credit(9, bytes);
        await p.Refuse(retry); await p.Reply(check, new { reason = "killed" });
        await Save(p, 1, [Peer.Space(space, "", "t2")], Peer.Studio); await p.Fence();
    }

    [TestMethod]
    public async Task ClosingDetachesWithoutReconcilingOrWaitingForProbesAndWrites()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target()], docs: true, save: true, terminalGet: true);
        var active = Peer.Space("active", "", Peer.Address);
        var missing = Peer.Space("missing", "", "t1");
        var pending = Peer.Space("pending", "", "t2");
        await p.ReplyLayout(active, missing, pending, Peer.Space("empty", ""));
        int probe = await Probe(p, "t1"); await Probe(p, "t2");
        await Save(p, 1, [active, missing, pending]); await p.Fence();
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = await p.Attach(mux);
        var closing = s.DisposeAsync();
        Assert.IsEmpty(await p.Expect(4, 2));
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.CatalogChanged += () => { if (s.Terminals.Count == 0) removed.TrySetResult(); };
        await p.Reply(probe, new { reason = "exited" });
        await p.WriteTerminalEvent(81, Peer.Address, "lost", null);
        await removed.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var spaces = s.Directory.SpacesFor(s.Directory.Machines.Single());
        await p.Write(4, 2, []);
        await closing.AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.AreEqual(AttachmentEndKind.Detached, (await lease.Completion).Kind);
        await p.ExpectEnd(); // No check for the newly missing active terminal.
        Assert.AreEqual(3, spaces.Count); // Ignore even a definitive result crossing the detach.
    }

    [TestMethod]
    public async Task ReconnectedMachineWaitsForOutstandingProbeButDiscardsItsStaleAnswer()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([], docs: true, remote: true, terminalGet: true, save: true);
        await p.ReplyLayout();
        var layout = Peer.Layout(Peer.Space("work", "", "t1"));
        await p.Reply(await p.ReadDocument(Peer.Studio), layout);
        int retired = await Probe(p, Peer.Studio + "/t1");
        await p.PollRemote(Peer.Studio, "studio", "unreachable");
        p.AdvancePoll(); await p.ListMachines(Peer.Machine()); await p.Reply(await p.ReadDocument(Peer.Studio), layout);
        await p.Fence(); // No duplicate request, even after reconnecting to the same machine ID.
        await p.Refuse(retired, "not_found");
        int current = await Probe(p, Peer.Studio + "/t1");
        await p.TerminalEvent(81, "studio/t1", "restarted", Peer.Target("studio/t1"));
        await p.Reply(current, new { reason = "killed" }); await p.Fence();
        Assert.AreEqual("work", s.Terminals.Single().Space.Id);
    }

    [TestMethod]
    public async Task LargeStaleLayoutDoesNotOverflowTheControlQueueOrBlockLocalAttachment()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target()], docs: true, remote: true, save: true, terminalGet: true);
        await p.ReplyLayout(Peer.Space("work", "", Peer.Address));
        var stale = Enumerable.Range(1000, 1500).Select(n => $"t{n}").ToArray();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        s.CatalogChanged += () => { if (s.Directory.SpacesFor(remote).Count != 0) ready.TrySetResult(); };
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("remote", "", stale)));
        await Probe(p, Peer.Studio + "/t1000");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        // Leave the remote unanswered. It must not exhaust the shared control outbox.
        while (true)
        {
            var frame = JsonElement.Parse(await p.Expect(0, 0));
            if (frame.GetProperty("method").GetString() == "terminal.get") continue;
            Assert.AreEqual("terminal.attach", frame.GetProperty("method").GetString());
            await p.Attached(frame.GetProperty("id").GetInt32());
            break;
        }
        Assert.IsTrue(await lease.Ready.WaitAsync(TimeSpan.FromSeconds(4)));
        await p.Detach(lease, 4);
    }

    [TestMethod, DataRow(false, true, true), DataRow(true, false, true), DataRow(true, true, false)]
    public async Task CleanupRequiresBothCapabilitiesAndAWritableDocument(bool get, bool save, bool versioned)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([], docs: true, terminalGet: get, save: save);
        var value = new { schema = 1, spaces = new[] { Peer.Space("missing", "", "t1"), Peer.Space("empty", "") } };
        await p.Reply(await p.ReadDocument(), versioned ? new { version = 1, value } : new { value });
        await p.Fence();
        Assert.AreEqual(2, s.Directory.SpacesFor(s.Directory.Machines.Single()).Count);
    }

    [TestMethod]
    public async Task RestartAndHolderLossInvalidateAnOutstandingDeathReport()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([], docs: true, save: true, terminalGet: true);
        await p.ReplyLayout(Peer.Space("work", "", "t1"));
        int stale = await Probe(p, "t1");
        await p.TerminalEvent(81, "t1", "restarted", Peer.Target("t1"));
        await p.TerminalEvent(82, "t1", "lost", null);
        await p.Reply(stale, new { reason = "killed" });
        int current = await Probe(p, "t1");
        await p.Reply(current, new { reason = "holder_lost", keep = true }); await p.Fence();
        Assert.AreEqual("work", s.Directory.SpacesFor(s.Directory.Machines.Single()).Single().Id);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task SettledRemoteActivityRechecksOtherRetainedTabsOnThatMachine(bool replacement)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("studio/t1")], docs: true, remote: true, save: true, terminalGet: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("work", "", "t1", "t2")));
        await p.Reply(await Probe(p, Peer.Studio + "/t2"), new { reason = "holder_lost" }); await p.Fence();

        await p.TerminalEvent(81, "studio/t1", "removed", null);
        await p.Call("machine.list");
        if (replacement) await p.TerminalEvent(82, "studio/t1", "restarted", Peer.Target("studio/t1"));
        await p.Fence();
        await p.ReplyMachines(Peer.Machine());
        if (!replacement) await Probe(p, Peer.Studio + "/t1");
        await Probe(p, Peer.Studio + "/t2"); await p.Fence();
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task OnlyAConfirmedRemovalInvalidatesAnOutstandingProbeAcrossRename(bool pollFirst)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("studio/t1")], docs: true, remote: true, save: true, terminalGet: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("work", "", "t1"))); await p.Fence();
        int lost = await p.WriteTerminalEvent(81, "studio/t1", "lost", null);
        int old = await Probe(p, Peer.Studio + "/t1"); await p.Credit(9, lost);
        if (pollFirst) { p.AdvancePoll(); await p.Call("machine.list"); }
        await p.TerminalEvent(82, "studio/t1", "removed", null);
        if (pollFirst)
        {
            await p.ReplyMachines(Peer.Machine("office"));
            await p.Call("machine.list");
            await p.Reply(old, new { reason = "holder_lost" }); await p.Fence();
            await p.ReplyMachines(Peer.Machine("office"));
        }
        else
        {
            await p.ListMachines(Peer.Machine("office")); await p.Fence();
            await p.Refuse(old, "not_found");
        }
        await p.Reply(await Probe(p, Peer.Studio + "/t1"), new { reason = "holder_lost" }); await p.Fence();
        Assert.AreEqual("work", s.Directory.SpacesFor(s.Directory.FindMachine(Peer.Studio)!).Single().Id);
    }

    [TestMethod]
    public async Task OnlyConfirmedRemoteRemovalRechecksARetainedTab()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("studio/t1")], docs: true, remote: true, save: true, terminalGet: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("work", "", "t1"))); await p.Fence();
        int lost = await p.WriteTerminalEvent(81, "studio/t1", "lost", null);
        int probe = await Probe(p, Peer.Studio + "/t1"); await p.Credit(9, lost);
        await p.Reply(probe, new { reason = "holder_lost" }); await p.Fence();
        await p.TerminalEvent(82, "studio/t1", "removed", null);
        await p.Call("machine.list"); await p.Fence();
        await p.ReplyMachines(Peer.Machine());
        await p.Refuse(await Probe(p, Peer.Studio + "/t1"), "not_found");
        await Save(p, 1, [], Peer.Studio); await p.Fence();
        Assert.IsEmpty(s.Directory.SpacesFor(s.Directory.FindMachine(Peer.Studio)!));
    }

    [TestMethod]
    public async Task RemovalOfAnAlreadyLostTabRechecksItsRecoveryState()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("t1")], docs: true, save: true, terminalGet: true);
        await p.ReplyLayout(Peer.Space("work", "", "t1")); await p.Fence();
        int lost = await p.WriteTerminalEvent(81, "t1", "lost", null);
        int probe = await Probe(p, "t1"); await p.Credit(9, lost);
        await p.Reply(probe, new { reason = "holder_lost" }); await p.Fence();
        int removed = await p.WriteTerminalEvent(82, "t1", "removed", null);
        int final = await Probe(p, "t1"); await p.Credit(9, removed);
        await p.Refuse(final, "not_found");
        await Save(p, 1, []); await p.Fence();
        Assert.IsEmpty(s.Directory.SpacesFor(s.Directory.Machines.Single()));
    }

    [TestMethod]
    public async Task TimedOutLaunchReleasesItsSavedPlacementOnAnIdleMachine()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([], docs: true, save: true, run: true, terminalGet: true);
        int read = await p.ReadDocument();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var launch = mux.CreateSpaceAsync(mux.CurrentSnapshot.Machines.Single().Id);
        var (run, args) = await p.Request("terminal.run");
        var space = args.GetProperty("labels").GetProperty("porchlight.space").GetString()!;
        await p.Reply(run, new { address = "t1" });
        await p.Reply(read, Peer.Layout(Peer.Space(space, "", "t1"))); await p.Fence();
        // The launch continuation may still be installing its timer after the reader's fence.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!launch.IsCompleted)
        {
            p.Clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(1, deadline.Token);
        }
        Assert.IsInstanceOfType<CreateResult.Failed>(await launch);
        // No intervening document or terminal change is needed to wake reconciliation.
        await p.Refuse(await Probe(p, "t1").WaitAsync(TimeSpan.FromSeconds(4)), "not_found");
        await Save(p, 1, []); await p.Fence();
        Assert.IsEmpty(s.Directory.SpacesFor(s.Directory.Machines.Single()));
    }

    [TestMethod, DataRow("exited"), DataRow("killed"), DataRow("not_found")]
    public async Task PermanentEndPrunesEveryOccurrenceAndDropsOnlyEmptiedSpaces(string outcome)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([new { address = "t2", state = "live", cwd = "/repo/live" }],
            docs: true, save: true, terminalGet: true);
        await p.ReplyLayout(Peer.Space("work", "/saved", "t1", "t2", "t1"), Peer.Space("gone", "/other", "t1"));
        int probe = await Probe(p, "t1"); await p.Fence();
        var local = s.Directory.Machines.Single();
        Assert.AreEqual("live", s.Directory.SpacesFor(local).First().DisplayName);
        Assert.AreEqual(2, s.Directory.SpacesFor(local).Count);
        if (outcome == "not_found") await p.Refuse(probe, outcome);
        else await p.Reply(probe, new { state = "finished", reason = outcome });
        int save = await Save(p, 1, [Peer.Space("work", "/saved", "t2")]);
        await p.Reply(save, new { version = 2 }); await p.Fence();
        Assert.AreEqual("work", s.Directory.SpacesFor(local).Single().Id);
    }
}
