using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class SpaceLayoutTests
{
    static readonly Machine Local = new("core-a", "actual-hostname", "connected", true);
    static readonly Machine Remote = new("core-b", "studio", "connected", false);
    static object Terminal(string address, string? label = null) => new { address, state = "live", labels = new Dictionary<string, string?> { ["porchlight.space"] = label } };

    [TestMethod]
    public async Task FirstSavedPlacementWinsOverLabelsAndDuplicateIdsOnItsOwnMachine()
    {
        using var p = new Peer();
        await using var s = await p.OpenWithLayouts([Terminal("t1", "sp2"), Terminal("t2"), Terminal("t3", "sp2"),
            Terminal("studio/t1", "sp1"), Terminal("studio/t2"), Terminal("studio/t3"), Terminal("studio/t4"),
            Terminal("studio/t5", "sp1")], remote: true);
        await p.ReplyLayout(Peer.Space("sp1", "/Review", "t1", "t2", "t1"),
            Peer.Space("sp2", @"C:\projects\Porchlight\", "t1"), Peer.Space("sp3", "/Empty"));
        await p.ReplyLayout(Peer.Space("sp1", "/Remote work", "t9", "t4", "t3"));
        await p.Fence();
        var dir = s.Directory;
        var local = dir.Machines.Single(m => m.IsLocal);
        var remote = dir.Machines.Single(m => !m.IsLocal);
        Assert.AreEqual("Local", local.DisplayName); Assert.AreEqual("studio", remote.DisplayName);
        CollectionAssert.AreEqual(new[] { "Review", "Porchlight", "Empty" }, dir.SpacesFor(local).Select(s => s.DisplayName).ToArray());
        CollectionAssert.AreEqual(new[] { "t1", "t2" }, dir.TerminalsIn(local, new("sp1", "Review")).Select(t => t.Address).ToArray());
        Assert.AreEqual("t3", dir.TerminalsIn(local, new("sp2", "Porchlight")).Single().Address);
        CollectionAssert.AreEqual(new[] { "studio/t4", "studio/t3", "studio/t1", "studio/t5" },
            dir.TerminalsIn(remote, new("sp1", "Remote work")).Select(t => t.Address).ToArray());
        Assert.AreEqual("studio/t2", dir.TerminalsIn(remote, TerminalSpace.Unassigned).Single().Address);
    }

    [TestMethod]
    public async Task UnplacedTabStaysAtTheTailUntilTheOwnerPublishesItsPosition()
    {
        static object Document(params string[] addresses) => new { version = 2, value = new { schema = 1,
            spaces = new[] { Peer.Space("work", "/Work", addresses) } } };
        static byte[] Event(int seq, string type, object data, string? terminal = null) =>
            [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq, type, terminal, data } }), 10];

        using var p = new Peer();
        await using var s = await p.OpenWithLayouts([Terminal("t2"), Terminal("t3"), Terminal("t4")]);
        string[] Order() => s.Directory.TerminalsIn(s.Directory.Machines.Single(), new("work", "Work")).Select(t => t.Address).ToArray();
        await p.ReplyLayout(Peer.Space("work", "/Work", "t3", "t4", "t2")); await p.Fence();
        CollectionAssert.AreEqual(new[] { "t3", "t4", "t2" }, Order());

        var created = Event(81, "created", Terminal("t1", "work"), "t1");
        await p.Write(9, 0, created); await p.Credit(9, created.Length);
        CollectionAssert.AreEqual(new[] { "t3", "t4", "t2", "t1" }, Order());

        var published = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.CatalogChanged += () => published.TrySetResult(Order());
        var change = Event(82, "doc", new { name = "porchlight" });
        await p.Write(9, 0, change); var read = await p.Request("doc.get"); await p.Credit(9, change.Length);
        Assert.AreEqual("porchlight", read.Args.GetProperty("name").GetString());
        await p.Reply(read.Id, Document("t3", "t1", "t4", "t2"));
        CollectionAssert.AreEqual(new[] { "t3", "t1", "t4", "t2" }, await published.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        await p.Fence(); // Unexpected RPCs (including layout writes) fail the ordered wire expectations.
    }

    [TestMethod]
    public void StartupUsesSidebarOrderButSkipsSpacesWithNoLiveTerminals()
    {
        var archive = new TerminalSpace("sp3", "Archive");
        var work = new TerminalSpace("sp2", "Work");
        var personal = new TerminalSpace("sp1", "Personal");
        var saved = new Dictionary<string, TerminalSpace[]> { [Local.Id] = [archive, work, personal] };
        var dir = new MachineDirectory([Local, Remote], [new("t1", null) { Space = personal },
            new("t2", null) { Space = work }, new("studio/t1", null)]) { LayoutSpaces = saved };
        Assert.AreEqual(work, dir.StartupSpace(Local, null));
        Assert.AreEqual(personal, dir.StartupSpace(Local, "t1"));
        Assert.AreEqual(TerminalSpace.Unassigned, dir.StartupSpace(Remote, null));
        Assert.IsNull(dir.StartupSpace(Local, "studio/t1")); // An explicit miss must not attach a neighbor.
        Assert.IsNull(dir.StartupSpace(Local, "t9"));
        var empty = new MachineDirectory([Local, Remote], []) { LayoutSpaces = saved };
        Assert.AreEqual(archive, empty.StartupSpace(Local, null));
        Assert.IsNull(empty.StartupSpace(Remote, null));
    }

    [TestMethod]
    public async Task OnlyAChangeToTheDocumentOrderMovesSavedRows()
    {
        using var p = new Peer();
        await using var s = await p.OpenWithLayouts([Terminal("t1", "z"), Terminal("t2"), Terminal("t3", "a"),
            Terminal("t4", "sp1"), Terminal("t5", "z")]);
        var local = s.Directory.Machines.Single();
        void AssertRows(params string?[] expected) => CollectionAssert.AreEqual(expected,
            s.Directory.SpacesFor(local).Select(space => space.Id).ToArray());
        AssertRows("a", "sp1", "z", null);
        var first = Peer.Space("sp3", "/Zulu");
        var second = Peer.Space("sp1", "/Project");
        var third = Peer.Space("sp2", "/Project");
        await p.ReplyLayout(first, second, third); await p.Fence();
        AssertRows("sp3", "sp1", "sp2", "a", "z", null);
        byte[] change = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new {
            seq = 81, type = "doc", data = new { name = "porchlight" } } }), 10];
        await p.Write(9, 0, change); await p.ReplyLayout(third, first, second); await p.Credit(9, change.Length);
        await p.Fence(); AssertRows("sp2", "sp3", "sp1", "a", "z", null);
    }

    [TestMethod]
    public async Task ReplacingLabelsMovesOrClearsMembershipWithoutInventingSpaceNames()
    {
        using var p = new Peer();
        await using var s = await p.OpenWithLayouts([Terminal("t1", "sp1")]);
        await p.ReplyLayout(); await p.Fence();
        async Task Labels(int seq, object labels)
        {
            byte[] change = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new {
                seq, type = "labels", terminal = "t1", data = new { labels } } }), 10];
            await p.Write(9, 0, change); await p.Credit(9, change.Length);
        }
        TerminalSpace Space() => s.Directory.SpacesFor(s.Directory.Machines.Single()).Single();
        Assert.AreEqual("~", Space().DisplayName);
        await Labels(81, new Dictionary<string,string> { ["porchlight.space"] = "sp2" });
        Assert.AreEqual("sp2", Space().Id);
        await Labels(82, new { });
        Assert.AreEqual(TerminalSpace.Unassigned, Space());
    }
}
