using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class SpaceLayoutTests
{
    static object Terminal(string address, string? label = null) => new { address, state = "live", labels = new Dictionary<string, string?> { ["porchlight.space"] = label } };

    [TestMethod]
    public async Task FirstSavedPlacementWinsOverLabelsAndDuplicateIdsOnItsOwnMachine()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Terminal("t1", "sp2"), Terminal("t2"), Terminal("t3", "sp2"),
            Terminal("studio/t1", "sp1"), Terminal("studio/t2"), Terminal("studio/t3"), Terminal("studio/t4"),
            Terminal("studio/t5", "sp1")], docs: true, remote: true);
        await p.ReplyLayout(Peer.Space("sp1", "/Review", "t1", "t2", "t1"),
            Peer.Space("sp2", @"C:\projects\Porchlight\", "t1"), Peer.Space("sp3", "/Empty"));
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout(Peer.Space("sp1", "/Remote work", "t9", "t4", "t3")));
        await p.Fence();
        var dir = s.Directory;
        var local = dir.Machines.Single(m => m.IsLocal);
        var remote = dir.Machines.Single(m => !m.IsLocal);
        Assert.AreEqual("test", local.Name);
        Assert.AreEqual(System.Net.Dns.GetHostName(), local.DisplayName);
        Assert.AreEqual("studio", remote.DisplayName);
        CollectionAssert.AreEqual(new[] { "Review", "Porchlight", "Empty" }, dir.SpacesFor(local).Select(s => s.DisplayName).ToArray());
        CollectionAssert.AreEqual(new[] { "t1", "t2" }, dir.TerminalsIn(local, new("sp1", "Review")).Select(t => t.Address).ToArray());
        Assert.AreEqual("t3", dir.TerminalsIn(local, new("sp2", "Porchlight")).Single().Address);
        CollectionAssert.AreEqual(new[] { "studio/t4", "studio/t3", "studio/t1", "studio/t5" },
            dir.TerminalsIn(remote, new("sp1", "Remote work")).Select(t => t.Address).ToArray());
        Assert.IsFalse(dir.ContainsRoot(new(remote.Id, "t2")));
    }

    [TestMethod]
    public async Task UnplacedTabStaysAtTheTailUntilTheOwnerPublishesItsPosition()
    {
        using var p = new Peer();
        var session = await p.OpenSnapshot([Terminal("t2"), Terminal("t3"), Terminal("t4")], docs: true);
        await using var mux = new HerdrCoreMultiplexer(session);
        var changes = mux.Observe();
        static string?[] Order(MultiplexerSnapshot snapshot) => snapshot.Machines.Single().Spaces.Single().Tabs
            .Select(tab => snapshot.Sessions[tab.Layout.FirstPane()].DisplayLocator).ToArray();
        await p.ReplyLayout(Peer.Space("work", "/Work", "t3", "t4", "t2"));
        CollectionAssert.AreEqual(new[] { "t3", "t4", "t2" }, Order(await changes()));

        await p.TerminalEvent(81, "t1", "created", Terminal("t1", "work"));
        CollectionAssert.AreEqual(new[] { "t3", "t4", "t2", "t1" }, Order(await changes()));

        await p.Reply(await p.ChangedDocument(82), Peer.Layout(Peer.Space("work", "/Work", "t3", "t1", "t4", "t2")));
        CollectionAssert.AreEqual(new[] { "t3", "t1", "t4", "t2" }, Order(await changes()));
        await p.Fence(); // Unexpected RPCs (including layout writes) fail the ordered wire expectations.
    }

    [TestMethod]
    public async Task OnlyAChangeToTheDocumentOrderMovesSavedRows()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Terminal("t1", "z"), Terminal("t2"), Terminal("t3", "a"),
            Terminal("t4", "sp1"), Terminal("t5", "z")], docs: true);
        var local = s.Directory.Machines.Single();
        void AssertRows(params string[] expected) => CollectionAssert.AreEqual(expected,
            s.Directory.SpacesFor(local).Select(space => space.Id).ToArray());
        AssertRows("a", "sp1", "z");
        var first = Peer.Space("sp3", "/Zulu");
        var second = Peer.Space("sp1", "/Project");
        var third = Peer.Space("sp2", "/Project");
        await p.ReplyLayout(first, second, third); await p.Fence();
        AssertRows("sp3", "sp1", "sp2", "a", "z");
        await p.Reply(await p.ChangedDocument(81), Peer.Layout(third, first, second));
        await p.Fence(); AssertRows("sp2", "sp3", "sp1", "a", "z");
    }

    [TestMethod]
    public async Task ReplacingLabelsMovesOrClearsMembershipWithoutInventingSpaceNames()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Terminal("t1", "sp1")], docs: true);
        await p.ReplyLayout(); await p.Fence();
        Task Labels(int seq, object labels) => p.TerminalEvent(seq, "t1", "labels", new { labels });
        TerminalSpace Space() => s.Directory.SpacesFor(s.Directory.Machines.Single()).Single();
        Assert.AreEqual("~", Space().DisplayName);
        await Labels(81, new Dictionary<string,string> { ["porchlight.space"] = "sp2" });
        Assert.AreEqual("sp2", Space().Id);
        await Labels(82, new { });
        Assert.IsEmpty(s.Directory.SpacesFor(s.Directory.Machines.Single()));
    }
}
