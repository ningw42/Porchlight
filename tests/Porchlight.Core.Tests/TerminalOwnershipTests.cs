using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalOwnershipTests
{
    static object Agent(string address, string? parent = null, object? labels = null, string? cwd = null) =>
        new { address, state = "live", parent, labels, cwd, status = new { state = "working", app = "pi" } };

    [TestMethod]
    public async Task ForeignTreesAndLooseTerminalsNeverEnterTheDirectoryRosterOrNotifications()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t1", labels: new Dictionary<string, string> { ["herdr.space"] = "work" }),
            Agent("t2", "t1"), Agent("t3", "peer/t2"), Agent("t4"),
            Agent("t5", labels: new Dictionary<string, string> { ["porchlight.space"] = " \t" }),
            Agent("t6", labels: new Dictionary<string, string> { ["porchlight.space"] = "bad\nid" })
        ], docs: true, save: true);
        await p.ReplyLayout();
        await p.Fence();
        foreach (var n in Enumerable.Range(1, 6))
            await p.TerminalEvent(80 + n, $"t{n}", "status", new { status = new { state = "blocked" } });

        Assert.IsEmpty(s.Directory.Terminals);
        Assert.IsEmpty(s.Directory.SpacesFor(s.Directory.Machines.Single()));
        Assert.IsEmpty(s.Agents);
        Assert.IsEmpty(s.DrainNotifications());
        await p.Fence();
    }

    [TestMethod]
    public async Task OnlyParentlessOwnedTerminalsBecomeTabsOrSupervisedAgents()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t1", labels: Peer.Labels), Agent("t2", "t1", Peer.Labels),
            Agent("t3"), Agent("t4", "t3", Peer.Labels), Agent("t5", "t6", Peer.Labels),
            Agent("t7", "t7", Peer.Labels), Agent("t8", " ", Peer.Labels)
        ], docs: false);
        Assert.AreEqual("t1", s.Terminals.Single().Address);
        Assert.AreEqual("t1", s.Agents.Single().Target.LocalId);
    }

    [TestMethod]
    public async Task ExactStartupWaitsOnlyForTheLiveTargetsAvailableOriginLayout()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t1"), new { address = "t2", state = "finished", parent = "t1" },
            Agent("studio/t3", "t2"), Agent("studio/t4", "t8"), Agent("studio/t5", "studio/t5"),
            Agent("studio/t6"), Agent("t7", "offline/t1"), Agent("t9", "core-studio/t6")
        ], docs: true, remote: true);
        var local = s.Directory.Machines.Single(m => m.IsLocal);
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        Assert.IsTrue(s.Directory.AwaitingLayout(local, new(local.Id, "t1")));
        Assert.IsTrue(s.Directory.AwaitingLayout(remote, new(remote.Id, "t3")));
        Assert.IsFalse(s.Directory.AwaitingLayout(local, new(local.Id, "t2"))); // finished
        Assert.IsFalse(s.Directory.AwaitingLayout(local, new(local.Id, "t8"))); // missing
        Assert.IsFalse(s.Directory.AwaitingLayout(local, new(local.Id, "t7"))); // unavailable origin
        Assert.IsFalse(s.Directory.AwaitingLayout(remote, new(remote.Id, "t4"))); // missing parent
        Assert.IsFalse(s.Directory.AwaitingLayout(remote, new(remote.Id, "t5"))); // cycle
        await p.ReplyLayout();
        int studio = await p.ReadDocument(Peer.Studio);
        await p.Fence();
        Assert.IsFalse(s.Directory.AwaitingLayout(local, new(local.Id, "t1")));
        Assert.IsFalse(s.Directory.AwaitingLayout(remote, new(remote.Id, "t3")));
        Assert.IsTrue(s.Directory.AwaitingLayout(local, new(local.Id, "t9")));
        await p.Reply(studio, Peer.Layout(Peer.Space("work", "/Work", "t6")));
        await p.Fence();
        Assert.IsFalse(s.Directory.AwaitingLayout(local, new(local.Id, "t9")));
        Assert.AreEqual("t9", s.Directory.Backstage.Single().Address);
    }

    [TestMethod]
    public async Task MirroredChildrenUseGatewayAddressesAndCollapseFinishedIntermediateHops()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t8", labels: Peer.Labels, cwd: "/Local"), Agent("studio/t8", cwd: "/Remote"),
            Agent("studio/t10", "t8", Peer.Labels), Agent("studio/t3", "core-studio/t9"),
            new { address = "studio/t9", state = "finished", parent = "studio/t10" },
            Agent("t1", "studio/t8"), Agent("studio/t7", "peer/t8"), Agent("t4", "unknown/t8")
        ], docs: true, remote: true, save: true);
        await p.ReplyLayout(Peer.Space("work", "", "t8"));
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("work", "/Saved", "t8")));
        await p.Fence();
        var directory = s.Directory;
        var local = directory.Machines.Single(m => m.IsLocal);
        var remote = directory.Machines.Single(m => !m.IsLocal);
        Assert.AreEqual(4, directory.Backstage.Count);
        var leaf = directory.Backstage.Single(t => t.Address == "studio/t3");
        Assert.AreEqual(new TerminalRef(Peer.Studio, "t3"), leaf.Target);
        Assert.AreSame(local, leaf.Origin);
        Assert.AreSame(directory.SpacesFor(local).Single(), leaf.Space);
        Assert.AreEqual("t8", leaf.Root?.Address);
        Assert.AreEqual("studio/t10", leaf.Parent?.Address);
        Assert.IsNull(leaf.Parent?.Parent);
        Assert.AreSame(remote, directory.Backstage.Single(t => t.Address == "t1").Origin);
        CollectionAssert.AreEqual(new[] { "studio/t7", "studio/t10", "studio/t3" },
            s.Agents.Single(a => a.Machine.Id == local.Id).Backstage.Select(t => t.Address).ToArray());
    }

    [TestMethod]
    public async Task BackstageUsesTheCurrentAliasToDisplayAnIdQualifiedChild()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Agent("t5", Peer.Address),
            Agent("core-studio/t3", Peer.Address)], docs: false, remote: true);
        var child = s.Directory.Backstage.First();
        Assert.AreEqual(new TerminalRef(Peer.Studio, "t3"), child.Target);
        Assert.AreEqual("studio/t3", child.Address);
    }

    [TestMethod]
    public async Task AReadOnlyLayoutContainingOnlyDescendantsCannotSupplyASurvivingSpace()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            new { address = "t1", state = "finished", labels = Peer.Labels }, Agent("t2", "t1", Peer.Labels)
        ], docs: true);
        await p.ReplyLayout(Peer.Space("work", "/Work", "t2"), Peer.Space("empty", "/Empty"));
        await p.Fence();
        Assert.AreEqual("empty", s.Directory.SpacesFor(s.Directory.Machines.Single()).Single().Id);
        Assert.IsNull(s.Directory.Backstage.Single().Space);
    }

    [TestMethod]
    public async Task DeepLineageSurvivesRemovalWithoutPromotingALabelledChild()
    {
        using var p = new Peer();
        var chain = Enumerable.Range(2, 33).Select(n => Agent($"t{n}", $"t{n - 1}"));
        await using var s = await p.OpenSnapshot([Agent("t1", labels: Peer.Labels), .. chain], docs: false);
        Assert.AreEqual("t34", s.Agents.Single().Backstage.Last().Address);
        await p.TerminalEvent(81, "t2", "labels", new { labels = new Dictionary<string, string> { ["porchlight.space"] = "other" } });
        await p.TerminalEvent(82, "t2", "removed", null);
        var children = s.Agents.Single().Backstage;
        Assert.AreEqual(32, children.Count);
        Assert.AreEqual("t3", children[0].Address);
        Assert.IsNull(children[0].Parent);
        Assert.AreEqual("work", children[^1].Space?.Id);
        Assert.AreEqual("t1", s.Terminals.Single().Address);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task DisconnectOfEitherMachineRetiresTheCardButNotTheWorkspace(bool remoteOrigin)
    {
        using var p = new Peer();
        string parent = remoteOrigin ? "studio/t8" : "t8", child = remoteOrigin ? "t9" : "studio/t9";
        await using var s = await p.OpenSnapshot([Peer.Owned(), Agent(parent, labels: Peer.Labels), Agent(child, parent)],
            docs: false, remote: true);
        var workspace = await p.Attach(s, _ => { });
        var target = s.Directory.Backstage.Single().Target;
        var card = s.Attach(target, 24, 80, _ => { }, AttachmentRole.Auxiliary);
        await p.Attached((await p.Request("terminal.attach")).Id, channel: 5, address: child);
        Assert.IsTrue(await card.Accepted);
        p.AdvancePoll();
        await p.ListMachines(Peer.Machine(state: "unreachable"));
        Assert.IsEmpty(await p.Expect(5, 2));
        await p.Write(5, 2, []);
        Assert.AreEqual(EndKind.Detached, (await card.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        Assert.IsEmpty(s.Directory.Backstage);
        await p.Detach(workspace, 4);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task RenamePreservesTabOrderAndCrossMachineLineageThroughAnExitedHop(bool eventsFirst)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t9", labels: Peer.Labels),
            Agent("t3", "studio/t9"), new { address = "studio/t4", state = "finished", parent = "t3" },
            Agent("t5", "studio/t4")], docs: false, remote: true);
        await p.TerminalEvent(81, "studio/t1", "created", Peer.Owned("studio/t1"));
        void Check(string alias)
        {
            CollectionAssert.AreEqual(new[] { alias + "/t9", alias + "/t1" }, s.Terminals.Select(t => t.Address).ToArray());
            var leaf = s.Directory.Backstage.Single(t => t.Address == "t5");
            Assert.AreEqual("t3", leaf.Parent?.Address);
            Assert.AreEqual(alias + "/t9", leaf.Root?.Address);
            Assert.AreEqual(Peer.Studio, leaf.Origin.Id);
        }
        async Task Echo()
        {
            await p.TerminalEvent(82, "studio/t9", "removed", null);
            if (eventsFirst) await p.Call("machine.list");
            await p.TerminalEvent(83, "studio/t1", "removed", null);
            await p.TerminalEvent(84, "office/t1", "created", Peer.Owned("office/t1"));
            await p.TerminalEvent(85, "office/t9", "created", Agent("office/t9", labels: Peer.Labels));
            await p.Fence();
        }
        if (eventsFirst) { await Echo(); Check("studio"); }
        else { p.AdvancePoll(); await p.Call("machine.list"); }
        await p.ReplyMachines(Peer.Machine("office"));
        await p.Fence(); Check("office");
        if (!eventsFirst) { await Echo(); Check("office"); }
    }

    [TestMethod]
    public async Task SplitRenameEchoKeepsTheAttachmentTabOrderAndAnExitedRootsSavedSpace()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t9"), Peer.Target("studio/t5"),
            Agent("t3", "studio/t5")], docs: true, remote: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("work", "", "t5"))); await p.Fence();
        await p.TerminalEvent(81, "studio/t5", "finished", new { reason = "exited" });
        await p.Reply(await p.ChangedDocument(82, remote: true), Peer.Layout(Peer.Space("work", ""))); await p.Fence();
        await p.TerminalEvent(83, "studio/t1", "created", Peer.Owned("studio/t1"));
        var root = await p.Attach(s, _ => { }, new(Peer.Studio, "t9"));
        await p.TerminalEvent(84, "studio/t9", "removed", null);
        await p.ListMachines(Peer.Machine("office")); await p.Fence();
        void Check()
        {
            CollectionAssert.AreEqual(new[] { "office/t9", "office/t1" }, s.Terminals.Select(t => t.Address).ToArray());
            var orphan = s.Directory.Backstage.Single();
            Assert.IsNull(orphan.Root); Assert.AreEqual("work", orphan.Space?.Id);
            Assert.AreEqual("office", orphan.Origin.Name);
        }
        Check();
        await p.TerminalEvent(85, "office/t9", "created", Peer.Owned("office/t9")); await p.Fence();
        await p.PollRemote(Peer.Studio, "office"); Check();
        root.Input([1]); CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 0));
        await p.Detach(root, 4);
    }

    [TestMethod]
    public async Task AReassignedParentAliasDoesNotAdoptThePreviousMachinesForeignChildren()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t1"), Agent("t2", "studio/t1", Peer.Labels)],
            docs: false, remote: true);
        Assert.IsEmpty(s.Directory.Backstage);
        p.AdvancePoll();
        await p.Call("machine.list");
        await p.TerminalEvent(81, "studio/t1", "created", Agent("studio/t1", labels: Peer.Labels));
        await p.TerminalEvent(82, "t3", "created", Agent("t3", "studio/t1"));
        await p.ReplyMachines(Peer.Machine(id: "replacement"));
        await p.Fence();
        Assert.AreEqual("t3", s.Directory.Backstage.Single().Address);
        Assert.AreEqual("studio/t1", s.Terminals.Single().Address);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task AResyncCannotReconnectAnOrphanToAReplacementOwner(bool removedFirst)
    {
        using var p = new Peer();
        var root = Peer.Owned("studio/t1"); var child = Agent("t2", "studio/t1");
        await using var s = await p.OpenSnapshot([root, child], docs: false, remote: true);
        Assert.AreEqual(Peer.Studio, s.Directory.Backstage.Single().Origin.Id);
        if (removedFirst)
        {
            p.AdvancePoll(); await p.ListMachines(); await p.Fence();
            Assert.IsEmpty(s.Directory.Backstage);
        }
        await p.Missed(81, root, child);
        await p.ListMachines(Peer.Machine(id: "replacement"));
        await p.Fence();
        Assert.AreEqual("replacement", s.Terminals.Single().Target.MachineId);
        Assert.IsEmpty(s.Directory.Backstage);
    }

    [TestMethod]
    public async Task ReassignedAliasDoesNotInheritThePreviousMachinesLiveTree()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t1", labels: Peer.Labels), Agent("studio/t2", "studio/t1")],
            docs: false, remote: true);
        Assert.AreEqual(new TerminalRef(Peer.Studio, "t2"), s.Agents.Single().Backstage.Single().Target);
        p.AdvancePoll();
        await p.ListMachines(Peer.Machine(id: "replacement"));
        await p.Fence();
        Assert.IsEmpty(s.Terminals);
        await p.TerminalEvent(81, "studio/t1", "created", Agent("studio/t1", labels: Peer.Labels));
        Assert.AreEqual("studio/t1", s.Terminals.Single().Address);
        Assert.IsEmpty(s.Agents.Single().Backstage);
    }

    [TestMethod]
    public async Task LabelsCannotMakeACycleOwned()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t1", "t3", Peer.Labels), Agent("t2", "t1"), Agent("t3", "t2")
        ], docs: false);
        Assert.IsEmpty(s.Agents);
        Assert.IsEmpty(s.Directory.Backstage);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true), DataRow(true, true)]
    public async Task ReassignedAliasKeepsTheReplacementTreeThatArrivedBeforeMachineList(bool resync, bool stalePoll)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t1", labels: Peer.Labels), Agent("studio/t2", "studio/t1")],
            docs: false, remote: true);
        p.AdvancePoll();
        await p.Call("machine.list");
        var root = Agent("studio/t1", labels: Peer.Labels, cwd: "/Replacement");
        var child = Agent("studio/t3", "studio/t1");
        if (resync)
        {
            await p.Missed(84, child, root);
        }
        else
        {
            await p.TerminalEvent(81, "studio/t2", "removed", null);
            await p.TerminalEvent(82, "studio/t1", "removed", null);
            await p.TerminalEvent(83, "studio/t3", "created", child);
            await p.TerminalEvent(84, "studio/t1", "created", root);
        }
        if (stalePoll)
        {
            // These records also predate the next request. A delayed reply to the old request
            // cannot claim them for the original machine, even when it reports no route change.
            await p.ReplyMachines(Peer.Machine());
            await p.Call("machine.list");
            await p.Fence();
        }
        await p.ReplyMachines(Peer.Machine(id: "replacement"));
        if (resync && !stalePoll)
            await p.ListMachines(Peer.Machine(id: "replacement"));
        await p.Fence();
        var agent = s.Agents.Single();
        Assert.AreEqual(new TerminalRef("replacement", "t1"), agent.Target);
        Assert.AreEqual("Replacement", agent.Terminal.Space.DisplayName);
        Assert.AreEqual(new TerminalRef("replacement", "t3"), agent.Backstage.Single().Target);
        Assert.IsEmpty(s.DrainNotifications());
    }
}
