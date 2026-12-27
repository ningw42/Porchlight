using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public class BackstageProjectionTests
{
    static readonly MachineId Home = new("kite"), Away = new("hazel");
    static readonly SpaceId Work = new("birch");
    static readonly MachineSnapshot Local = new(Home, "Desk", true, MachineState.Connected, "", null, []);
    static readonly MachineSnapshot Remote = new(Away, "Lab", false, MachineState.Connected, "", null, []);

    [TestMethod]
    public void SpaceGroupsDistinctPanesBeforeOrphansButAgentMachineAndPanelessSpaceStayFlat()
    {
        TerminalSessionId left = new("north"), right = new("south"), active = new("current"),
            firstLeft = new("x"), firstRight = new("j"), secondLeft = new("z"), orphan = new("h"), selected = new("y"), machineOnly = new("q");
        SpaceSnapshot space = new(Work, Home, "Work", [
            new(new("v"), Work, "Pair", "Pair", new SplitNode(SplitDirection.Horizontal, .5, new PaneNode(left), new PaneNode(right))),
            new(new("a"), Work, "Notes", "Notes", new PaneNode(active))]);
        var snapshot = MultiplexerSnapshot.Connecting(0).Next(default, [Local with { Spaces = [space] }, Remote],
            [new(left, Home, ""), new(right, Home, ""), new(active, Home, ""), new(firstLeft, Home, "Shell"),
             new(firstRight, Away, "Shell"), new(secondLeft, Home, "Shell"), new(orphan, Away, "Loose"), new(selected, Home, "Shell"), new(machineOnly, Home, "Machine")],
            [new(orphan, Home, Work), new(firstLeft, Home, Work, left), new(firstRight, Home, Work, right), new(secondLeft, Home, Work, left),
             new(machineOnly, Home), new(selected, Home, Work, active)], [new(left, new("Pi"), AgentStatus.Working)]);

        var catalog = new BackstageCatalog(snapshot);
        Assert.AreEqual(5, catalog.Count(new(Home, Work)));
        Assert.AreEqual(1, catalog.Count(new(Home)));
        Assert.AreEqual(2, catalog.Count(new(Home, Work, left)));
        Assert.AreEqual(0, catalog.Count(new(Away, AgentTarget: left)));
        var picker = catalog.Project(new(Home, Work), active);
        var rows = picker.Filter().Rows;
        CollectionAssert.AreEqual(new[] { selected, firstLeft, secondLeft, firstRight, orphan }, rows.Select(r => r.Session.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "Notes", "Pair", "Pair", "Pair", "Orphans" }, rows.Select(r => r.Header).ToArray());
        Assert.AreNotEqual(rows[2].OriginPane, rows[3].OriginPane);
        Assert.AreEqual("Orphans", picker.Filter("loose").Rows.Single().Header);
        Assert.AreEqual("Lab", rows[3].ExecutionMachine.DisplayName);
        Assert.IsTrue(rows[3].ShowExecution);
        Assert.IsFalse(rows[2].ShowExecution);

        var agent = catalog.Project(new(Home, AgentTarget: left)).Filter().Rows;
        CollectionAssert.AreEqual(new[] { firstLeft, secondLeft }, agent.Select(r => r.Session.Id).ToArray());
        Assert.IsTrue(agent.All(r => r.Header == null));
        var machine = catalog.Project(new(Home)).Filter().Rows.Single();
        Assert.AreEqual(machineOnly, machine.Session.Id);
        Assert.IsNull(machine.Header);
        var flat = snapshot.Next(default, snapshot.Machines, snapshot.Sessions.Values,
            snapshot.Backstage.Select(entry => entry with { OriginPaneSessionId = null }), []);
        rows = new BackstageCatalog(flat).Project(new(Home, Work)).Filter().Rows;
        CollectionAssert.AreEqual(new[] { orphan, firstLeft, firstRight, secondLeft, selected }, rows.Select(r => r.Session.Id).ToArray());
        Assert.IsTrue(rows.All(r => r.Header == null));
    }

    [TestMethod]
    public void DeepFamiliesShowOnlyTwoStepsAndSearchBeyondTheLastBranch()
    {
        var ids = Enumerable.Range(0, 33).Select(i => new TerminalSessionId($"opaque {90 - i}")).ToArray();
        var snapshot = MultiplexerSnapshot.Connecting(0).Next(default, [Local],
            ids.Select((id, i) => new TerminalSessionSnapshot(id, Home, i == 0 ? "Root" : $"Task {i}", Folder: "/work", DisplayLocator: "here")),
            ids.Select((id, i) => new BackstageEntry(id, Home, ParentSessionId: i == 0 ? null : ids[i - 1])).Reverse(), []);
        var picker = new BackstageCatalog(snapshot).Project(new(Home));
        var rows = picker.Filter().Rows;
        CollectionAssert.AreEqual(ids, rows.Select(r => r.Session.Id).ToArray());
        Assert.IsTrue(rows.Skip(2).All(r => r.Depth == 2));
        Assert.IsTrue(rows[0].StartsBranch);
        Assert.IsTrue(rows[1].StartsBranch);
        Assert.IsTrue(rows[2].HasElbow);
        Assert.IsFalse(rows[2].StartsBranch);
        Assert.AreEqual("/work", rows[2].Detail.ToString());
        Assert.IsFalse(rows[3].HasElbow);
        Assert.AreEqual("From Task 2", rows[3].Detail.ToString());
        var last = picker.Filter("Task 32").Rows.Single();
        Assert.AreEqual(0, last.Depth);
        Assert.IsFalse(last.HasElbow);
        Assert.IsFalse(last.OuterRail || last.InnerRail);
        Assert.AreEqual("here", last.Locator);
        Assert.AreEqual("From Task 31", last.Detail.ToString());
        rows = picker.Filter("  rOOt ").Rows;
        Assert.HasCount(33, rows);
        Assert.AreEqual("From Root", rows[1].Detail.ToString());
        Assert.AreEqual("Under Root", rows[^1].Detail.ToString());

        var cut = snapshot.Next(default, [Local], snapshot.Sessions.Values.Where(s => s.Id != ids[12]),
            snapshot.Backstage.Where(e => e.SessionId != ids[12]).Select(e => e.ParentSessionId == ids[12] ? e with { ParentSessionId = null } : e), []);
        var revised = new BackstageCatalog(cut).Project(new(Home));
        Assert.HasCount(12, revised.Filter("Root").Rows);
        var newRoot = revised.Filter().Rows.Single(r => r.Session.Id == ids[13]);
        Assert.IsNull(newRoot.ParentTitle);
        Assert.AreEqual(0, newRoot.Depth);
        Assert.AreEqual("/work", newRoot.Detail.ToString());
    }

    [TestMethod]
    public void MatchesHiddenMetadataOnTheSecondLine()
    {
        TerminalSessionId pane = new("pine"), start = new("anchor"), hidden = new("cedar"), leaf = new("branch"), end = new("twig");
        SpaceSnapshot space = new(Work, Home, "Work", [new(new("key"), Work, "Planning", "Planning", new PaneNode(pane))]);
        var snapshot = MultiplexerSnapshot.Connecting(0).Next(default, [Local with { Spaces = [space] }],
            [new(pane, Home, "Main"), new(start, Home, "Check"), new(hidden, Home, "Build"),
             new(leaf, Home, "Check", new("Editor"), "/code/unique/archive", "client#3"), new(end, Home, "Tests", DisplayLocator: "check-4")],
            [new(start, Home, Work, pane), new(hidden, Home, Work, pane, start), new(leaf, Home, Work, pane, hidden),
             new(end, Home, Work, pane, leaf)], [new(pane, new("Pi"), AgentStatus.Working)]);
        var picker = new BackstageCatalog(snapshot).Project(new(Home, AgentTarget: pane));
        var matches = picker.Filter("cHeCk").Rows;
        // The root's title matches, so the entire live family remains visible.
        Assert.HasCount(4, matches);
        Assert.AreEqual("Editor", picker.Filter("  dItoR ").Rows.Single().Detail.ToString());
        Assert.AreEqual("/code/unique/archive", picker.Filter("UNIQUE").Rows.Single().Detail.ToString());
        Assert.AreEqual("From Build", picker.Filter("#3").Rows.Single().Detail.ToString());
        Assert.AreEqual("Planning", picker.Filter("plann").Rows[0].Detail.ToString());
        Assert.AreEqual("", picker.Filter().Rows[0].Detail.ToString());
        Assert.IsEmpty(picker.Filter("pine").Rows);
    }

    [TestMethod]
    public void HighlightFollowsIdentityThroughSearchAndSkippedRepaintsWithoutSelectingHeadings()
    {
        TerminalSessionId first = new("ash"), second = new("lake"), third = new("cliff");
        var initial = MultiplexerSnapshot.Connecting(0).Next(default, [Local],
            [new(first, Home, "Worker"), new(second, Home, "Worker"), new(third, Home, "Spare")],
            [new(first, Home), new(second, Home), new(third, Home)], []);
        var picker = new BackstageCatalog(initial).Project(new(Home));
        Assert.AreEqual(0, picker.Filter().SelectedIndex);
        Assert.AreEqual(1, picker.Filter("work", second).SelectedIndex);
        Assert.AreEqual(0, picker.Filter("spare", second).SelectedIndex);
        Assert.AreEqual(2, picker.Filter("", third).SelectedIndex);
        Assert.AreEqual(-1, picker.Filter("absent", second).SelectedIndex);

        var skipped = initial.Next(default, [Local], [], [], []);
        var reordered = skipped.Next(default, [Local], initial.Sessions.Values, initial.Backstage.Reverse(), []);
        Assert.AreEqual(0, new BackstageCatalog(reordered).Project(new(Home)).Filter("work", second).SelectedIndex);
        var gone = reordered.Next(default, [Local], [initial.Sessions[first]], [new(first, Home)], []);
        Assert.AreEqual(0, new BackstageCatalog(gone).Project(new(Home)).Filter("work", second).SelectedIndex);
    }

    [TestMethod]
    public void SameMachineIsAvailableForInspectionWithoutAnExecutionCue()
    {
        TerminalSessionId id = new("pearl");
        var snapshot = MultiplexerSnapshot.Connecting(0).Next(default, [Local], [new(id, Home, "Solo", Folder: " ")],
            [new(id, Home)], []);
        var row = new BackstageCatalog(snapshot).Project(new(Home)).Filter().Rows.Single();
        Assert.AreEqual("Desk", row.ExecutionMachine.DisplayName);
        Assert.IsFalse(row.ShowExecution);
        Assert.AreEqual("", row.Locator);
        Assert.AreEqual("", row.Detail.ToString());
    }

    [TestMethod]
    public void FilteringSplitsVisibleBranchesWithoutConnectingAcrossAHiddenParent()
    {
        TerminalSessionId root = new("key"), hidden = new("moss"), leaf = new("bark"), child = new("fern"), sibling = new("star");
        var snapshot = MultiplexerSnapshot.Connecting(0).Next(default, [Local],
            [new(root, Home, "Base", DisplayLocator: "hit"), new(hidden, Home, "Hidden"), new(leaf, Home, "Leaf", DisplayLocator: "hit"),
             new(child, Home, "Subtask", DisplayLocator: "hit"), new(sibling, Home, "Sibling", DisplayLocator: "hit")],
            [new(root, Home), new(hidden, Home, ParentSessionId: root), new(leaf, Home, ParentSessionId: hidden),
             new(child, Home, ParentSessionId: leaf), new(sibling, Home, ParentSessionId: root)], []);
        var rows = new BackstageCatalog(snapshot).Project(new(Home)).Filter("hit").Rows;
        CollectionAssert.AreEqual(new[] { root, leaf, child, sibling }, rows.Select(r => r.Session.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 0, 1, 0 }, rows.Select(r => r.Depth).ToArray());
        Assert.AreEqual("From Hidden", rows[1].Detail.ToString());
        Assert.AreEqual("From Base", rows[^1].Detail.ToString());
    }

    [TestMethod]
    public void InterleavedFamiliesKeepRootAndSiblingOrderEvenWhenAChildComesFirst()
    {
        TerminalSessionId integration = new("acorn"), upload = new("oak"), unit = new("elm"),
            deploy = new("tulip"), build = new("bell"), report = new("ivy");
        var snapshot = MultiplexerSnapshot.Connecting(0).Next(default, [Local, Remote],
            [new(integration, Away, "Integration"), new(upload, Home, "Upload"), new(unit, Home, "Unit"),
             new(deploy, Home, "Deploy"), new(build, Home, "Build"), new(report, Home, "Report")],
            [new(integration, Home, ParentSessionId: build), new(upload, Home, ParentSessionId: deploy),
             new(unit, Home, ParentSessionId: build), new(deploy, Home), new(build, Home),
             new(report, Home, ParentSessionId: unit)], []);

        var picker = new BackstageCatalog(snapshot).Project(new(Home));
        var joined = picker.Filter("  buILD › UniT ").Rows.Single();
        Assert.AreEqual(report, joined.Session.Id);
        Assert.AreEqual("Under Build › Unit", joined.Detail.ToString());
        var rows = picker.Filter().Rows;
        CollectionAssert.AreEqual(new[] { deploy, upload, build, integration, unit, report }, rows.Select(r => r.Session.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 0, 1, 1, 2 }, rows.Select(r => r.Depth).ToArray());
        Assert.IsFalse(rows[1].OuterRail);
        Assert.IsTrue(rows[3].OuterRail);
        Assert.IsFalse(rows[4].OuterRail);
        Assert.IsTrue(rows[4].StartsBranch);
        Assert.AreEqual("Unit", rows[5].ParentTitle);
        Assert.IsTrue(rows.All(r => r.Header == null));
    }
}
