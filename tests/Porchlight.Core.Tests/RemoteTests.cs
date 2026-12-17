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
        clock.Advance(TimeSpan.FromSeconds(5)); await p.Call("machine.list");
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
        clock.Advance(TimeSpan.FromHours(1)); await p.Fence(); // settled: no further RPCs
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

        s.RefreshMachines(); await p.Call("machine.list"); // Explicit refresh wins the scheduled slot.
        clock.Advance(TimeSpan.FromMinutes(2)); await p.Fence();
        await Machines(p, Machine(state: "connecting")); await p.Fence();
        Assert.AreEqual(0, changes);
        await ExpectMachinePoll(p, clock);
        s.RefreshMachines(); clock.Advance(TimeSpan.FromMinutes(2)); await p.Fence(); // No overlapping list.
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
    public async Task ConnectingRemoteStopsPollingOnSettledError(string state)
    {
        using var p = new Peer(); var clock = new FakeTimeProvider();
        await using var s = await OpenConnecting(p, clock);
        await ExpectMachinePoll(p, clock);
        await Machines(p, Machine(state: state)); await p.Fence();
        Assert.AreEqual(state, s.Directory.Machines.Single(m => !m.IsLocal).State);
        clock.Advance(TimeSpan.FromHours(1)); await p.Fence();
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
        s.RefreshMachines(); s.RefreshMachines();
        var lease = s.Attach(new(Id, Local), 26, 89, _ => { });
        lease.Input([65]); await p.Call("machine.list");
        var (id,q) = await p.Request("terminal.attach"); Assert.AreEqual(Id + "/" + Local, q.GetProperty("terminal").GetString());
        await Machines(p, Machine(id:refreshedId)); // even a matching alias can now refer to a different machine
        await p.Attached(id,address:replyAddress,auto:false);
        Assert.AreEqual(valid,await lease.Accepted.WaitAsync(TimeSpan.FromSeconds(4)));
        if (!valid) { Assert.AreEqual(EndKind.Disconnected,(await s.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind); await p.ExpectEnd(); return; }
        CollectionAssert.AreEqual(new byte[]{65},await p.Expect(4,0));
        lease.Input([27,91,99], synchronousReply:true); // older remote path: must still send DATA
        CollectionAssert.AreEqual(new byte[]{27,91,99},await p.Expect(4,0));
        await p.Write(4,0,"remote paint"u8.ToArray()); await p.Credit(4,12);
        await p.Detach(lease,4); await p.Fence();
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
                s.RefreshMachines(); await p.Call("machine.list"); await Machines(p, Machine(state:state));
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(4));
            } finally { s.CatalogChanged -= Notify; }
        }
        // A local viewer does not freeze the remote picker or its machine.list subscription.
        var local = await p.Attach(s, _ => {});
        await Refresh("unreachable"); Assert.AreEqual(Local,s.Terminals.Single().Address);
        await Refresh("connected"); Assert.AreEqual(2,s.Terminals.Count);
        var evt = JsonSerializer.SerializeToUtf8Bytes(new { method="event", @params=new {seq=81, type="removed", terminal=Remote} });
        await p.Write(9,0,[..evt,10]); await p.Credit(9,evt.Length+1);
        Assert.AreEqual(Local,s.Terminals.Single().Address);
        // Late close feedback still needs to distinguish the removed remote from its local twin.
        Assert.AreEqual(Remote, s.Directory.AddressOf(new(Id, Local)));
        Assert.AreEqual(Local, s.Directory.AddressOf(new(s.Identity.Id, Local)));
        local.Focus(true); CollectionAssert.AreEqual(new byte[]{1},await p.Expect(4,4));
        await p.Detach(local,4);
    }
}
