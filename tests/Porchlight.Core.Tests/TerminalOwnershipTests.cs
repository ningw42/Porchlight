using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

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
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        await p.ReplyLayout();
        await p.Fence();
        foreach (var n in Enumerable.Range(1, 6))
            await p.TerminalEvent(80 + n, $"t{n}", "status", new { status = new { state = "blocked" } });

        Assert.IsEmpty(s.Directory.Terminals);
        Assert.IsEmpty(s.Directory.SpacesFor(s.Directory.Machines.Single()));
        Assert.IsEmpty(mux.CurrentSnapshot.Agents);
        Assert.IsEmpty(mux.DrainAttention());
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
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        Assert.AreEqual(mux.SessionId("t1"), mux.CurrentSnapshot.Agents.Single().SessionId);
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
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var snapshot = mux.CurrentSnapshot;
        var agent = snapshot.Agents.Single(a => a.SessionId == mux.SessionId("t8"));
        CollectionAssert.AreEqual(new[] { "studio/t7", "studio/t10", "studio/t3" },
            snapshot.BackstageLocators(agent.SessionId));
    }

    [TestMethod]
    [DataRow("studio/t3", "studio/t3")]
    [DataRow("studio/t3", "core-studio/t3")]
    [DataRow("core-studio/t3", "studio/t3")]
    [DataRow("core-studio/t3", "core-studio/t3")]
    public async Task MirroredAncestryUsesTheSameIdentityAcrossSpellingsAndRenames(string middle, string parent)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent(Peer.Address, labels: Peer.Labels), Agent(middle, Peer.Address), Agent("t4", parent)
        ], docs: true, remote: true);
        var local = s.Directory.Machines.Single(m => m.IsLocal);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var hop = new TerminalRef(Peer.Studio, "t3");
        var leaf = new TerminalRef(local.Id, "t4");
        Assert.IsTrue(s.Directory.AwaitingLayout(local, hop));
        Assert.IsTrue(s.Directory.AwaitingLayout(local, leaf));
        await p.ReplyLayout(Peer.Space("work", "", Peer.Address));
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout());
        await p.Fence();

        void Check(string alias)
        {
            var directory = s.Directory;
            var root = directory.Terminals.Single();
            var origin = directory.Machines.Single(m => m.IsLocal);
            Assert.AreEqual(Peer.Address, root.Address);
            Assert.AreEqual("work", root.Space.Id);
            Assert.IsFalse(directory.AwaitingLayout(origin, hop));
            Assert.IsFalse(directory.AwaitingLayout(origin, leaf));
            var branch = directory.Backstage;
            CollectionAssert.AreEqual(new[] { alias + "/t3", "t4" }, branch.Select(t => t.Address).ToArray());
            var snapshot = mux.CurrentSnapshot;
            var agent = snapshot.Agents.Single();
            CollectionAssert.AreEqual(branch.Select(t => t.Address).ToArray(),
                snapshot.BackstageLocators(agent.SessionId));
            foreach (var node in branch)
            {
                Assert.AreSame(origin, node.Origin);
                Assert.AreSame(root.Space, node.Space);
                Assert.AreSame(root, node.Root);
            }
            Assert.AreEqual(hop, branch[0].Target);
            Assert.AreEqual(alias, branch[0].Machine.Name);
            Assert.IsNull(branch[0].Parent);
            Assert.AreEqual(leaf, branch[1].Target);
            Assert.AreSame(origin, branch[1].Machine);
            Assert.AreSame(branch[0], branch[1].Parent);
        }
        Check("studio");
        await p.TerminalEvent(81, "studio/t3", "removed", null);
        await p.ListMachines(Peer.Machine("office"));
        await p.Fence();
        Check("office");
        await p.TerminalEvent(82, "office/t3", "created", Agent("office/t3", Peer.Address));
        await p.Fence();
        Check("office");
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

    static void AssertCollapsed(MachineDirectory directory)
    {
        var leaf = directory.Backstage.Single();
        Assert.AreEqual("t4", leaf.Address);
        Assert.IsNull(leaf.Parent);
        Assert.AreSame(directory.Terminals.Single(), leaf.Root);
        Assert.IsTrue(leaf.Origin.IsLocal);
    }

    [TestMethod]
    [DataRow(Peer.Studio, true)]
    [DataRow(Peer.Studio, false)]
    [DataRow("Core-ID-not-an-alias", true)]
    public async Task FinishedOrOfflineIdQualifiedHopCollapsesAcrossRename(string id, bool finished)
    {
        using var p = new Peer();
        var middle = id + "/t3";
        await using var s = await p.OpenSnapshot([Peer.Owned(), Agent(middle, Peer.Address), Agent("t4", middle)],
            docs: false, machines: [Peer.Machine(id: id)]);
        Assert.AreEqual("studio/t3", s.Directory.Backstage.Last().Parent?.Address);

        if (finished) await p.TerminalEvent(81, middle, "finished", new { reason = "exited" });
        else await p.PollRemote(id, "studio", "unreachable");
        AssertCollapsed(s.Directory);
        await p.PollRemote(id, "office", finished ? "connected" : "unreachable");
        AssertCollapsed(s.Directory);
        if (!finished)
        {
            await p.PollRemote(id, "office");
            Assert.AreEqual("office/t3", s.Directory.Backstage.Last().Parent?.Address);
            await p.TerminalEvent(81, middle, "removed", null);
            await p.PollRemote(id, "office");
            AssertCollapsed(s.Directory);
        }
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task AnAliasEchoCannotReorderAnIdQualifiedHopOrKeepItAliveAfterExit(bool eventsFirst)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Peer.Owned(), Agent("core-studio/t3", Peer.Address), Agent("t4", "studio/t3"), Agent("t5", Peer.Address)
        ], docs: false, remote: true);
        await p.TerminalEvent(81, "studio/t3", "title", new { title = "Editing" });
        Assert.AreEqual("Editing", s.Directory.Backstage.First().Title);
        if (!eventsFirst) await p.PollRemote(Peer.Studio, "office");
        await p.TerminalEvent(82, "office/t3", "created", Agent("office/t3", Peer.Address));
        if (eventsFirst)
        {
            Assert.AreEqual("studio/t3", s.Directory.Backstage.First().Address);
            await p.ListMachines(Peer.Machine("office")); await p.Fence();
        }
        CollectionAssert.AreEqual(new[] { "office/t3", "t4", "t5" }, s.Directory.Backstage.Select(t => t.Address).ToArray());
        await p.TerminalEvent(83, "core-studio/t3", "finished", new { reason = "exited" });
        CollectionAssert.AreEqual(new[] { "t4", "t5" }, s.Directory.Backstage.Select(t => t.Address).ToArray());
        Assert.IsNull(s.Directory.Backstage.First().Parent);
    }

    [TestMethod]
    [DataRow("studio/t3", false)]
    [DataRow("core-studio/t3", false)]
    [DataRow(null, false)]
    [DataRow("studio/t3", true)]
    [DataRow("core-studio/t3", true)]
    [DataRow(null, true)]
    public async Task MissingMirrorsCollapseOnlyAfterConfirmationAndAnyRenameGracePeriod(string? removal, bool rename)
    {
        using var p = new Peer();
        var root = Peer.Owned();
        var child = Agent("t4", "studio/t3");
        await using var s = await p.OpenSnapshot([root, Agent("core-studio/t3", Peer.Address), child], docs: false, remote: true);
        if (removal == null) await p.Missed(81, root, child);
        else await p.TerminalEvent(81, removal, "removed", null);
        Assert.AreEqual("studio/t3", s.Directory.Backstage.Last().Parent?.Address);
        await p.ListMachines(Peer.Machine(rename ? "office" : "studio")); await p.Fence();
        if (rename && removal != null)
        {
            Assert.AreEqual("office/t3", s.Directory.Backstage.Last().Parent?.Address);
            await p.PollRemote(Peer.Studio, "office");
        }
        AssertCollapsed(s.Directory);
    }

    [TestMethod]
    [DataRow("studio/t3", "core-studio/t3")]
    [DataRow("core-studio/t3", "studio/t3")]
    public async Task RenameKeepsTheNewSpellingFromAMissedSnapshot(string oldAddress, string newAddress)
    {
        using var p = new Peer();
        var root = Peer.Owned();
        var leaf = Agent("t4", "core-studio/t3");
        await using var s = await p.OpenSnapshot([root, Agent(oldAddress, Peer.Address), leaf], docs: false, remote: true);
        var current = new { address = newAddress, state = "live", parent = Peer.Address, name = "current" };
        await p.Missed(81, root, current, leaf);
        await p.ListMachines(Peer.Machine("office")); await p.Fence();
        await p.PollRemote(Peer.Studio, "office");
        var branch = s.Directory.Backstage;
        CollectionAssert.AreEqual(new[] { "office/t3", "t4" }, branch.Select(t => t.Address).ToArray());
        Assert.AreEqual("current", branch[0].Title);
        Assert.AreSame(branch[0], branch[1].Parent);
    }

    [TestMethod]
    public async Task RenameKeepsARestartUnderAnotherSpellingInsteadOfTheExitedHop()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(),
            new { address = "core-studio/t3", state = "finished", parent = Peer.Address }, Agent("t4", "studio/t3")
        ], docs: false, remote: true);
        AssertCollapsed(s.Directory);
        await p.TerminalEvent(81, "studio/t3", "restarted", Agent("studio/t3", Peer.Address));
        Assert.AreEqual("studio/t3", s.Directory.Backstage.Last().Parent?.Address);
        await p.PollRemote(Peer.Studio, "office");
        Assert.AreEqual("office/t3", s.Directory.Backstage.Last().Parent?.Address);
    }

    [TestMethod]
    public async Task AnIdQualifiedExitCancelsTheExpectedAliasCreationEcho()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Peer.Owned(), Agent("studio/t3", Peer.Address), Agent("t4", "studio/t3"), Peer.Target("studio/t7")
        ], docs: false, remote: true);
        await p.PollRemote(Peer.Studio, "office");
        await p.TerminalEvent(81, "office/t7", "removed", null);
        await p.Call("machine.list");
        await p.TerminalEvent(82, "core-studio/t3", "finished", new { reason = "exited" });
        AssertCollapsed(s.Directory);
        // A fresh arrival on the possibly reassigned alias must wait, not bypass the hold as a rename echo.
        await p.TerminalEvent(83, "office/t3", "created", Agent("office/t3", Peer.Address));
        AssertCollapsed(s.Directory);
        await p.ReplyMachines(Peer.Machine("office"));
        await p.ListMachines(Peer.Machine("office")); await p.Fence();
        Assert.AreEqual("office/t3", s.Directory.Backstage.Last().Parent?.Address);
    }

    [TestMethod, DataRow("finished"), DataRow("lost")]
    public async Task AReplacementExitUnderAnotherSpellingCannotSurviveRename(string state)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Peer.Owned(), Agent("core-studio/t3", Peer.Address), Agent("t4", "studio/t3")
        ], docs: false, remote: true);
        await p.TerminalEvent(81, "studio/t3", "restarted", new { address = "studio/t3", state, parent = Peer.Address });
        AssertCollapsed(s.Directory);
        await p.PollRemote(Peer.Studio, "office");
        AssertCollapsed(s.Directory);
    }

    [TestMethod]
    public async Task AnIdQualifiedRemovalKeepsASwapBufferedUntilConfirmation()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Agent("left/t1", Peer.Address), Agent("t2", "a/t1")],
            docs: false, machines: [Peer.Machine("a", "left"), Peer.Machine("b", "right")]);
        await p.TerminalEvent(81, "left/t1", "removed", null);
        await p.Call("machine.list");
        await p.TerminalEvent(82, "b/t1", "created", Agent("b/t1", Peer.Address));
        CollectionAssert.AreEqual(new[] { "a/t1", "t2" }, s.Directory.Backstage.Select(t => t.Address).ToArray());
        await p.ReplyMachines(Peer.Machine("b", "left"), Peer.Machine("a", "right")); await p.Fence();
        CollectionAssert.AreEqual(new[] { "b/t1", "t2" }, s.Directory.Backstage.Select(t => t.Address).ToArray());
        Assert.AreEqual(new TerminalRef("left", "t1"), s.Directory.Backstage.Last().Parent?.Target);
    }

    [TestMethod]
    [DataRow("core-studio")]
    [DataRow("Core-ID-not-an-alias")]
    [DataRow("peer")]
    [DataRow("test")]
    public async Task ConnectedGatewayPrefixesNeverRequestAnImmediateMachineList(string prefix)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned()], docs: false,
            machines: [Peer.Machine(), Peer.Machine("other", "Core-ID-not-an-alias")]);
        var address = prefix + "/t3";
        await p.TerminalEvent(81, address, "created", Agent(address, Peer.Address));
        await p.Fence(); // A machine.list queued after credit would precede the heartbeat credit.
        Assert.AreEqual("t3", s.Directory.Backstage.Single().Target.LocalId);
    }

    [TestMethod]
    public async Task QualifiedRootsAndChildrenShareOnePlacementAcrossSpellings()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("core-studio/t1", labels: Peer.Labels), Agent("t2", "studio/t1"),
            Agent("core-studio/t3", "test/t2", Peer.Labels), Agent("t4", "peer/t2"),
            Agent("studio/t5", "core-studio/t5", Peer.Labels), Agent("t6", "/t2"),
            Agent("studio/t7", "t2"), Agent("core-studio/t7", "t2"),
            Agent("t8", labels: Peer.Labels), Agent("peer/t8", labels: Peer.Labels)
        ], docs: true, remote: true);
        var remote = s.Directory.FindMachine(Peer.Studio)!;
        Assert.IsFalse(s.Directory.AwaitingLayout(remote, new(Peer.Studio, "t5")));
        Assert.IsFalse(s.Directory.AwaitingLayout(remote, new(s.Identity.Id, "t6")));
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(
            Peer.Space("work", "", "t1"), Peer.Space("children", "", "t3", "t5", "t7")));
        await p.Fence();
        var directory = s.Directory;
        CollectionAssert.AreEqual(new[] { "t8", "studio/t1" }, directory.Terminals.Select(t => t.Address).ToArray());
        Assert.AreEqual("work", directory.SpacesFor(remote).Single().Id);
        CollectionAssert.AreEqual(new[] { "t2", "studio/t3", "t4", "studio/t7" },
            directory.Backstage.Select(t => t.Address).ToArray());
        foreach (var child in directory.Backstage)
        {
            Assert.AreSame(remote, child.Origin);
            Assert.AreEqual("studio/t1", child.Root?.Address);
        }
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
        await using var mux = await p.OpenMultiplexer([Agent("t1", labels: Peer.Labels), .. chain]);
        Assert.AreEqual(mux.SessionId("t34"), mux.CurrentSnapshot.Backstage.Last().SessionId);
        await p.TerminalEvent(81, "t2", "labels", new { labels = new Dictionary<string, string> { ["porchlight.space"] = "other" } });
        await p.TerminalEvent(82, "t2", "removed", null);
        var snapshot = mux.CurrentSnapshot;
        var agent = snapshot.Agents.Single();
        Assert.AreEqual(mux.SessionId("t1"), agent.SessionId);
        var children = snapshot.Backstage;
        Assert.AreEqual(32, children.Length);
        Assert.IsTrue(children.All(b => b.OriginPaneSessionId == agent.SessionId));
        Assert.AreEqual(mux.SessionId("t3"), children[0].SessionId);
        Assert.IsNull(children[0].ParentSessionId);
        Assert.AreEqual(snapshot.FindPlacement(agent.SessionId)!.Space.Id, children[^1].OriginSpaceId);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task DisconnectOfEitherMachineRetiresTheCardButNotTheWorkspace(bool remoteOrigin)
    {
        using var p = new Peer();
        string parent = remoteOrigin ? "studio/t8" : "t8", child = remoteOrigin ? "t9" : "studio/t9";
        await using var s = await p.OpenSnapshot([Peer.Owned(), Agent(parent, labels: Peer.Labels), Agent(child, parent)],
            docs: false, remote: true);
        await using var mux = new HerdrCoreMultiplexer(s);
        var workspace = await p.Attach(mux);
        var card = await p.Attach(mux, address: child, channel: 5);
        p.AdvancePoll();
        await p.ListMachines(Peer.Machine(state: "unreachable"));
        Assert.IsEmpty(await p.Expect(5, 2));
        await p.Write(5, 2, []);
        Assert.AreEqual(AttachmentEndKind.Detached, (await card.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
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
        await using var mux = new HerdrCoreMultiplexer(s);
        var root = await p.Attach(mux, address: "studio/t9");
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
        root.SendInput([1]); CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 0));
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

    [TestMethod]
    [DataRow(false, "studio/t1", "t2")]
    [DataRow(true, "studio/t1", "t2")]
    [DataRow(false, "studio/t1", "peer/t2")]
    [DataRow(true, "studio/t1", "peer/t2")]
    [DataRow(false, "core-studio/t1", "peer/t2")]
    public async Task AResyncCannotReconnectAnOrphanToAReplacementOwner(bool removedFirst, string originalParent, string child)
    {
        using var p = new Peer();
        var root = Peer.Owned("studio/t1");
        await using var s = await p.OpenSnapshot([root, Agent("t2", originalParent)], docs: false, remote: true);
        Assert.AreEqual(Peer.Studio, s.Directory.Backstage.Single().Origin.Id);
        Assert.AreEqual("t2", s.Directory.Backstage.Single().Address);
        if (removedFirst)
        {
            p.AdvancePoll(); await p.ListMachines(); await p.Fence();
            Assert.IsEmpty(s.Directory.Backstage);
        }
        await p.Missed(81, root, Agent(child, "studio/t1"));
        await p.ListMachines(Peer.Machine(id: "replacement"));
        await p.Fence();
        Assert.AreEqual("replacement", s.Terminals.Single().Target.MachineId);
        Assert.IsEmpty(s.Directory.Backstage);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task RetiredMachineLeavesNeitherIdQualifiedRecordsNorParentLinks(bool removeFirst)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Peer.Owned(), Agent("core-studio/t3", Peer.Address), Agent("t4", "core-studio/t3"), Agent("t5", "studio/t3")
        ], docs: false, remote: true);
        Assert.AreEqual(3, s.Directory.Backstage.Count);
        if (removeFirst)
        {
            p.AdvancePoll(); await p.ListMachines(); await p.Fence();
            Assert.IsEmpty(s.Directory.Backstage);
        }
        // Even reuse of the old ID as an alias must not revive its record.
        p.AdvancePoll();
        await p.ListMachines(Peer.Machine(id: "replacement"), Peer.Machine(Peer.Studio, "another"));
        await p.Fence();
        Assert.IsEmpty(s.Directory.Backstage);
        await p.TerminalEvent(81, "studio/t3", "created", Agent("studio/t3", Peer.Address));
        await p.TerminalEvent(82, "core-studio/t3", "created", Agent("core-studio/t3", Peer.Address));
        CollectionAssert.AreEqual(new[] { "studio/t3", "core-studio/t3" },
            s.Directory.Backstage.Select(t => t.Address).ToArray());
    }

    [TestMethod]
    public async Task ReassignedAliasDoesNotInheritThePreviousMachinesLiveTree()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t1", labels: Peer.Labels), Agent("studio/t2", "studio/t1")],
            docs: false, remote: true);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var before = mux.CurrentSnapshot;
        var child = before.Backstage.Single();
        Assert.AreEqual(before.Agents.Single().SessionId, child.OriginPaneSessionId);
        Assert.AreEqual(mux.SessionId("studio/t2"), child.SessionId);
        p.AdvancePoll();
        await p.ListMachines(Peer.Machine(id: "replacement"));
        await p.Fence();
        Assert.IsEmpty(s.Terminals);
        await p.TerminalEvent(81, "studio/t1", "created", Agent("studio/t1", labels: Peer.Labels));
        Assert.AreEqual("studio/t1", s.Terminals.Single().Address);
        Assert.AreNotEqual(before.Agents.Single().SessionId, mux.CurrentSnapshot.Agents.Single().SessionId);
        Assert.IsEmpty(mux.CurrentSnapshot.Backstage);
    }

    [TestMethod]
    public async Task LabelsCannotMakeACycleOwned()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t1", "t3", Peer.Labels), Agent("t2", "t1"), Agent("t3", "t2")
        ], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        Assert.IsEmpty(mux.CurrentSnapshot.Agents);
        Assert.IsEmpty(mux.CurrentSnapshot.Backstage);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true), DataRow(true, true)]
    public async Task ReassignedAliasKeepsTheReplacementTreeThatArrivedBeforeMachineList(bool resync, bool stalePoll)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t1", labels: Peer.Labels), Agent("studio/t2", "studio/t1")],
            docs: false, remote: true);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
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
        var snapshot = mux.CurrentSnapshot;
        var agent = snapshot.Agents.Single();
        var placement = snapshot.FindPlacement(agent.SessionId)!;
        Assert.AreEqual(new MachineId("replacement"), placement.Session.ExecutionMachineId);
        Assert.AreEqual("studio/t1", placement.Session.DisplayLocator);
        Assert.AreEqual("Replacement", placement.Space.DisplayName);
        var backstage = snapshot.Backstage.Single();
        Assert.AreEqual(agent.SessionId, backstage.OriginPaneSessionId);
        Assert.AreEqual(mux.SessionId("studio/t3"), backstage.SessionId);
        Assert.AreEqual(new MachineId("replacement"), snapshot.Sessions[backstage.SessionId].ExecutionMachineId);
        Assert.IsEmpty(mux.DrainAttention());
    }
}
