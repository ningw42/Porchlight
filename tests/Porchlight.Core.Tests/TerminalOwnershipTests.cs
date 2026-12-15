using System.Text.Json;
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
    public async Task QualifiedDescendantsShareTheirSavedAncestorsSpaceAfterAllDirectTabs()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t8", labels: Peer.Labels, cwd: "/Local"), Agent("t1", "studio/t8"),
            Agent("studio/t10", "t8", cwd: "/Child"), Agent("studio/t3", "core-studio/t9"),
            Agent("studio/t9", "studio/t10"), Agent("studio/t8", cwd: "/Project"),
            Agent("studio/t7", "peer/t8"), Agent("studio/t6", "t6"),
            Agent("studio/t4", "t5"), Agent("studio/t5", "studio/t4")
        ], docs: true, remote: true, save: true);
        await p.ReplyLayout(Peer.Space("work", "", "t8"));
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("work", "/Saved", "t8")));
        await p.Fence();
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        var space = s.Directory.SpacesFor(remote).Single();
        Assert.AreEqual("Project", space.DisplayName);
        CollectionAssert.AreEqual(new[] { "t8", "studio/t8", "studio/t3", "studio/t9", "studio/t10" },
            s.Terminals.Select(t => t.Address).ToArray());
        var root = s.Agents.Single(a => a.Machine == remote);
        var child = root.SubAgents.Single();
        var grandchild = child.SubAgents.Single();
        var leaf = grandchild.SubAgents.Single();
        Assert.AreEqual(("studio/t8", "studio/t10", "studio/t9", "studio/t3"),
            (root.Target.Address, child.Target.Address, grandchild.Target.Address, leaf.Target.Address));
        Assert.AreSame(space, leaf.Terminal.Space);
        Assert.AreSame(space, s.Directory.StartupSpace(remote, "studio/t3"));
    }

    [TestMethod]
    public async Task TheHopLimitCountsFromTheLastDirectAncestorNotAnInheritedTab()
    {
        using var p = new Peer();
        var chain = Enumerable.Range(2, 33).Select(n => Agent($"t{n}", $"t{n - 1}"));
        await using var s = await p.OpenSnapshot([Agent("t1", labels: Peer.Labels), .. chain], docs: false);
        var local = s.Directory.Machines.Single();
        Assert.AreEqual("work", s.Directory.StartupSpace(local, "t33")?.Id);
        Assert.IsNull(s.Directory.StartupSpace(local, "t34"));

        await p.TerminalEvent(81, "t2", "labels", new { labels = new Dictionary<string, string> { ["porchlight.space"] = "other" } });
        Assert.AreEqual("other", s.Directory.StartupSpace(local, "t34")?.Id);
        await p.TerminalEvent(82, "t2", "lost", null);
        Assert.AreEqual("t1", s.Terminals.Single().Address);
        Assert.IsEmpty(s.Agents.Single().SubAgents);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public async Task LosingTheLiveParentDetachesItsStillRunningChildWithoutAHandoff(bool killAccepted, bool otherSpace)
    {
        using var p = new Peer();
        var survivor = otherSpace ? Agent("t2", labels: new Dictionary<string, string> { ["porchlight.space"] = "other" }) : Peer.Owned("t2");
        await using var s = await p.OpenSnapshot([Peer.Owned("t1"), survivor, Agent(Peer.Address, "t1")], docs: false);
        var target = new TerminalRef(s.Identity.Id, Peer.Address);
        var selection = new SelectedTabExit(target, "work");
        s.TrackSelection(selection);
        var before = s.Directory;
        if (killAccepted) { selection.BeginKill(); selection.KillAccepted(); }
        var lease = await p.Attach(s, _ => { });
        int bytes = await p.WriteTerminalEvent(81, "t1", "finished", null);
        Assert.IsEmpty(await p.Expect(4, 2));
        await p.Write(4, 2, []);
        await p.Credit(9, bytes);
        Assert.AreEqual(EndKind.Detached, (await lease.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        Assert.AreEqual("t2", s.Terminals.Single().Address);
        selection.StreamEnded(EndKind.Detached, paneFocused: false);
        Assert.AreEqual(killAccepted ? TabHandoff.Revoke : null, selection.Reconcile(s.Directory, before));
        await p.Fence();
    }

    [TestMethod]
    public async Task ReassignedAliasDoesNotInheritThePreviousMachinesLiveTree()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t1", labels: Peer.Labels), Agent("studio/t2", "t1")],
            docs: false, remote: true);
        Assert.AreEqual("studio/t2", s.Agents.Single().SubAgents.Single().Target.Address);
        s.RefreshMachines();
        await p.Reply((await p.Request("machine.list")).Id,
            new { machines = new[] { new { id = "replacement", name = "studio", state = "connected" } } });
        await p.Fence();
        Assert.IsEmpty(s.Terminals);
        await p.TerminalEvent(81, "studio/t1", "created", Agent("studio/t1", labels: Peer.Labels));
        Assert.AreEqual("studio/t1", s.Terminals.Single().Address);
        Assert.IsEmpty(s.Agents.Single().SubAgents);
    }

    [TestMethod]
    public async Task AReportingCycleKeepsTheDirectAncestorAboveItsTemporaryChildren()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            Agent("t1", "t3", Peer.Labels), Agent("t2", "t1"), Agent("t3", "t2")
        ], docs: false);
        var root = s.Agents.Single();
        Assert.AreEqual("t1", root.Target.Address);
        var child = root.SubAgents.Single();
        Assert.AreEqual("t2", child.Target.Address);
        Assert.AreEqual("t3", child.SubAgents.Single().Target.Address);
        Assert.IsEmpty(child.SubAgents.Single().SubAgents);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true), DataRow(true, true)]
    public async Task ReassignedAliasKeepsTheReplacementTreeThatArrivedBeforeMachineList(bool resync, bool stalePoll)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Agent("studio/t1", labels: Peer.Labels), Agent("studio/t2", "t1")],
            docs: false, remote: true);
        s.RefreshMachines();
        int list = (await p.Request("machine.list")).Id;
        var root = Agent("studio/t1", labels: Peer.Labels, cwd: "/Replacement");
        var child = Agent("studio/t3", "t1");
        if (resync)
        {
            byte[] missed = [.. JsonSerializer.SerializeToUtf8Bytes(new { method = "missed",
                @params = new { seq = 84, terminals = new[] { child, root } } }), 10];
            await p.Write(9, 0, missed); await p.Credit(9, missed.Length);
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
            await p.Reply(list, new { machines = new[] { new { id = Peer.Studio, name = "studio", state = "connected" } } });
            await p.Fence();
            s.RefreshMachines();
            list = (await p.Request("machine.list")).Id;
        }
        await p.Reply(list, new { machines = new[] { new { id = "replacement", name = "studio", state = "connected" } } });
        await p.Fence();
        var agent = s.Agents.Single();
        Assert.AreEqual(new TerminalRef("replacement", "studio/t1"), agent.Target);
        Assert.AreEqual("Replacement", agent.Terminal.Space.DisplayName);
        Assert.AreEqual(new TerminalRef("replacement", "studio/t3"), agent.SubAgents.Single().Target);
        Assert.IsEmpty(s.DrainNotifications());
    }
}
