using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class SpaceLayoutTests
{
    static readonly HerdMachine Local = new("core-a", "actual-hostname", "connected", true);
    static readonly HerdMachine Remote = new("core-b", "studio", "connected", false);
    static object Terminal(string address, string? label = null) => new { address, state = "live", labels = new Dictionary<string, string?> { ["herdr.space"] = label } };

    [TestMethod]
    public void LayoutPanesWinOverLabelsAndMachineLocalIdsDoNotCollide()
    {
        var catalog = new TerminalCatalog();
        catalog.Snapshot(JsonSerializer.SerializeToElement(new { seq = 1, terminals = new[] {
            Terminal("t1", "sp2"), Terminal("t2"), Terminal("t3", "sp2"), Terminal("studio/t1", "sp1"), Terminal("studio/t2") } }));
        var local = SpaceLayout.Read(Wire.Parse("""
          {"spaces":[{"id":"sp1","name":"Review","tabs":[{"root":{"type":"stack","children":[{"type":"row","children":[{"type":"block","content":{"terminal":"t1"}}]}],"floating":[{"content":{"terminal":"t2"}}]}}]},
                     {"id":"sp2","name":"","folder":"C:\\projects\\Porchlight\\"},{"id":"sp3","name":"Empty"}]}
          """u8.ToArray()));
        var remote = SpaceLayout.Read(Wire.Parse("""{"spaces":[{"id":"sp1","name":"Remote work"}]}"""u8.ToArray()));
        var dir = catalog.Directory([Local, Remote], new Dictionary<string, SpaceLayout> { [Local.Id] = local, [Remote.Id] = remote });
        Assert.AreEqual("Local", Local.DisplayName); Assert.AreEqual("studio", Remote.DisplayName);
        CollectionAssert.AreEqual(new[] { "Review", "Porchlight", "Empty" }, dir.SpacesFor(Local).Select(s => s.DisplayName).ToArray());
        CollectionAssert.AreEqual(new[] { "t1", "t2" }, dir.TerminalsIn(Local, new("sp1", "Review")).Select(t => t.Address).ToArray());
        Assert.AreEqual("t3", dir.TerminalsIn(Local, new("sp2", "Porchlight")).Single().Address);
        Assert.AreEqual("studio/t1", dir.TerminalsIn(Remote, new("sp1", "Remote work")).Single().Address);
        Assert.AreEqual("studio/t2", dir.TerminalsIn(Remote, TerminalSpace.Unassigned).Single().Address);
    }

    [TestMethod]
    public void TabsFollowSavedOrderThenUnplacedAddressesOnTheirOwnMachine()
    {
        var catalog = new TerminalCatalog();
        catalog.Snapshot(JsonSerializer.SerializeToElement(new { seq = 1, terminals = new[] {
            Terminal("studio/t5", "sp1"), Terminal("studio/t2"), Terminal("studio/t1", "sp1"),
            Terminal("studio/t4"), Terminal("studio/t3"), Terminal("t1", "sp1") } }));
        var layouts = new Dictionary<string, SpaceLayout>();
        void Publish(params string[][] tabs) => layouts[Remote.Id] = SpaceLayout.Read(JsonSerializer.SerializeToElement(new {
            spaces = new[] { new { id = "sp1", tabs = tabs.Select(ids => new { root = new { type = "row",
                children = ids.Select(id => new { type = "block", content = new { terminal = id } }) } }) } } }));
        string[] Strip() => catalog.Directory([Local, Remote], layouts).TerminalsIn(Remote, new("sp1", "Work")).Select(t => t.Address).ToArray();

        Publish(["t9", "t4", "t2"], ["t3"]); // Missing pane, split tab, then a second tab.
        CollectionAssert.AreEqual(new[] { "studio/t4", "studio/t2", "studio/t3", "studio/t1", "studio/t5" }, Strip());
        Publish(["t3"], ["t4", "t2"]);
        CollectionAssert.AreEqual(new[] { "studio/t3", "studio/t4", "studio/t2", "studio/t1", "studio/t5" }, Strip());
    }

    [TestMethod]
    public async Task UnplacedTabStaysAtTheTailUntilTheOwnerPublishesItsPosition()
    {
        static object Document(params string[] addresses) => new { value = new { spaces = new[] { new {
            id = "work", name = "Work", active = "tab-t3", tabs = addresses.Select(a => new { id = "tab-" + a,
                root = new { type = "block", content = new { terminal = a } } }) } } } };
        static byte[] Event(int seq, string type, object data, string? terminal = null) =>
            [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq, type, terminal, data } }), 10];

        using var p = new Peer();
        var opening = CoreSession.ConnectAsync(p.Endpoint);
        await p.Hello(docs: true); await p.Call("events.subscribe");
        await p.Reply(2, new { channel = 9, seq = 80, terminals = new[] { Terminal("t2"), Terminal("t3"), Terminal("t4") } });
        await using var s = await opening;
        string[] Order() => s.Directory.TerminalsIn(s.Directory.Machines.Single(), new("work", "Work")).Select(t => t.Address).ToArray();
        await p.Reply((await p.Request("doc.get")).Id, Document("t3", "t4", "t2")); await p.Fence();
        CollectionAssert.AreEqual(new[] { "t3", "t4", "t2" }, Order());

        var created = Event(81, "created", new { address = "t1", state = "live",
            labels = new Dictionary<string, string> { ["herdr.space"] = "work", ["herdr.tab"] = "tab-t1" } }, "t1");
        await p.Write(9, 0, created); await p.Credit(9, created.Length);
        CollectionAssert.AreEqual(new[] { "t3", "t4", "t2", "t1" }, Order());

        var published = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.CatalogChanged += () => published.TrySetResult(Order());
        var change = Event(82, "doc", new { name = "herdr-app" });
        await p.Write(9, 0, change); var read = await p.Request("doc.get"); await p.Credit(9, change.Length);
        Assert.AreEqual("herdr-app", read.Args.GetProperty("name").GetString());
        await p.Reply(read.Id, Document("t3", "t1", "t4", "t2"));
        CollectionAssert.AreEqual(new[] { "t3", "t1", "t4", "t2" }, await published.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        await p.Fence(); // Unexpected RPCs (including layout writes) fail the ordered wire expectations.
    }

    [TestMethod]
    public void NestedFloatsFollowOrdinaryPanesBeforeTheNextTabAndDuplicateKeysKeepTheirFirstTab()
    {
        var catalog = new TerminalCatalog();
        catalog.Snapshot(JsonSerializer.SerializeToElement(new { seq = 1,
            terminals = Enumerable.Range(1, 6).Select(i => Terminal($"studio/t{i}", "work")) }));
        var layout = SpaceLayout.Read(Wire.Parse("""
          {"spaces":[{"id":"shadow","tabs":[{"root":{"type":"block","content":{"terminal":"studio/t2"}}}]},
            {"id":"work","tabs":[{"name":"Split","root":{"type":"column","children":[
              {"type":"row","children":[{"type":"block","content":{"terminal":"t4"},"floating":[{"content":{"terminal":"t1"}}]},
                {"type":"block","content":{"terminal":"studio/t3"}}]}, {"type":"block","content":{"terminal":"t2"}}]}},
              {"name":"Next","root":{"type":"row","children":[{"type":"block","content":{"terminal":"t1"}},
                {"type":"block","content":{"terminal":"t6"}}]}}]}]}
          """u8.ToArray()));
        var dir = catalog.Directory([Remote], new Dictionary<string, SpaceLayout> { [Remote.Id] = layout });
        Assert.IsEmpty(dir.TerminalsIn(Remote, new("shadow", "Shadow"))); // Machine-local t2 wins over earlier studio/t2.
        var tabs = dir.TerminalsIn(Remote, new("work", "Work"));
        CollectionAssert.AreEqual(new[] { "studio/t4", "studio/t3", "studio/t2", "studio/t1", "studio/t6", "studio/t5" },
            tabs.Select(t => t.Address).ToArray());
        CollectionAssert.AreEqual(new[] { "Split", "Split", "Split", "Split", "Next" }, tabs.Take(5).Select(t => t.Title).ToArray());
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
    public void OnlyAChangeToTheDocumentOrderMovesSavedRows()
    {
        var catalog = new TerminalCatalog();
        var layouts = new Dictionary<string, SpaceLayout>();
        void Publish(params TerminalSpace[] rows) => layouts[Local.Id] = SpaceLayout.Read(JsonSerializer.SerializeToElement(new {
            spaces = rows.Select(s => new { id = s.Id, name = s.DisplayName }) }));
        void AssertRows(params TerminalSpace[] expected) => CollectionAssert.AreEqual(expected,
            catalog.Directory([Local], layouts).SpacesFor(Local).ToArray());

        var first = new TerminalSpace("sp3", "Zulu");
        var second = new TerminalSpace("sp1", "Project");
        var third = new TerminalSpace("sp2", "Project");
        Publish(first, second, third, second with { DisplayName = "Ignored duplicate ID" });
        AssertRows(first, second, third);

        var a = new TerminalSpace("a", "a");
        var z = new TerminalSpace("z", "z");
        catalog.Snapshot(JsonSerializer.SerializeToElement(new { seq = 1, terminals = new[] {
            Terminal("t1", "z"), Terminal("t2"), Terminal("t3", "a"), Terminal("t4", "sp1"), Terminal("t5", "z") } }));
        AssertRows(first, second, third, a, z, TerminalSpace.Unassigned);

        first = first with { DisplayName = "Alpha" };
        Publish(first, second, third);
        AssertRows(first, second, third, a, z, TerminalSpace.Unassigned);
        Publish(third, first, second);
        AssertRows(third, first, second, a, z, TerminalSpace.Unassigned);

        layouts.Clear();
        AssertRows(a, new TerminalSpace("sp1", "sp1"), z, TerminalSpace.Unassigned);
    }

    [TestMethod]
    public void ReplacingLabelsMovesOrClearsMembershipWithoutInventingSpaceNames()
    {
        var catalog = new TerminalCatalog();
        catalog.Snapshot(JsonSerializer.SerializeToElement(new { seq = 1, terminals = new[] { Terminal("t1", "sp1") } }));
        void Labels(int seq, object labels) => Assert.IsTrue(catalog.Consume([..JsonSerializer.SerializeToUtf8Bytes(new {
            method = "event", @params = new { seq, type = "labels", terminal = "t1", data = new { labels } } }), 10]));
        Assert.AreEqual("sp1", catalog.Directory([Local]).SpacesFor(Local).Single().DisplayName);
        Labels(2, new Dictionary<string,string> { ["herdr.space"] = "sp2" });
        Assert.AreEqual("sp2", catalog.Directory([Local]).SpacesFor(Local).Single().Id);
        Labels(3, new { });
        Assert.AreEqual(TerminalSpace.Unassigned, catalog.Directory([Local]).SpacesFor(Local).Single());
    }
}
