using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalNameTests
{
    static readonly Machine Local = new("local", "home", "connected", true), Remote = new("remote", "studio", "connected", false);
    static bool Send(TerminalCatalog catalog, int seq, string type, object? data, string address = "t1") =>
        catalog.Consume([..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq, type, terminal = address, data } }), 10]);

    [TestMethod]
    public void ForegroundRoundTripUsesArgvAndNeverUsesTheOscTitleOfANonAgent()
    {
        var catalog = new TerminalCatalog();
        catalog.Snapshot(Wire.Parse("""
            {"seq":4,"terminals":[{"state":"live","address":"t1","argv":["C:\\bin\\pwsh.exe"],"title":"OSC is not the program"},
                               {"state":"live","address":"studio/t1","foreground":{"argv":["/bin/tig"]}}]}
            """u8.ToArray()));
        string Title(string address = "t1") => catalog.Directory([Local, Remote]).Terminals.Single(t => t.Address == address).Title;
        Assert.AreEqual("pwsh", Title()); Assert.AreEqual("Git Changes", Title("studio/t1"));
        Assert.IsTrue(Send(catalog, 5, "foreground", new { name = "ignored", argv = new[] { @"C:\Tools\LAZYGIT.EXE" } }));
        Assert.AreEqual("Git Changes", Title());
        Assert.IsFalse(Send(catalog, 4, "foreground", null)); Assert.AreEqual("Git Changes", Title());
        Assert.IsTrue(Send(catalog, 6, "foreground", null)); Assert.AreEqual("pwsh", Title());
        Assert.AreEqual("Git Changes", Title("studio/t1"));
    }

    [TestMethod]
    public void RootAgentReportEnablesTheLiveTitleAndClearingItRestoresTheCurrentProgram()
    {
        var catalog = new TerminalCatalog();
        catalog.Snapshot(Wire.Parse("""
            {"seq":1,"terminals":[{"state":"live","address":"t1","argv":["bash"],
              "status":{"app":"claude-code","title":"Not the terminal title"},"title":"✳ Fix tests"}]}
            """u8.ToArray()));
        string Title() => catalog.Directory([Local]).Terminals.Single().Title;
        Assert.AreEqual("Fix tests", Title());
        Send(catalog, 2, "title", new { title = "✻ ~/checkout" }); Assert.AreEqual("Claude Code", Title());
        Send(catalog, 3, "title", new { title = "[ ! ] Update README" }); Assert.AreEqual("Update README", Title());
        Send(catalog, 4, "foreground", new { argv = new[] { "gitui" } }); Assert.AreEqual("Update README", Title());
        Send(catalog, 5, "status", new { status = (object?)null, records = new[] { new { app = "pi" } } });
        Assert.AreEqual("Git Changes", Title());
        Send(catalog, 6, "status", new { status = new { app = "pi" } }); Assert.AreEqual("Update README", Title());
        Send(catalog, 7, "title", new { title = "" }); Assert.AreEqual("Pi", Title());
    }

    [TestMethod]
    [DataRow("⠹ [topic] Review", "[topic] Review")]
    [DataRow("✻ [ . ] Ready", "Ready")]
    [DataRow("  π ⠇ Plan", "π ⠇ Plan")]
    [DataRow("π ⠇ Plan", "π Plan")]
    [DataRow("✓ “Opening quote”", "“Opening quote”")]
    [DataRow("💡 𐐀 topic", "𐐀 topic")]
    [DataRow("t1", "Claude Code")]
    [DataRow("CLAUDE", "Claude Code")]
    [DataRow(@"✻ C:\work", "Claude Code")]
    [DataRow("✓ /work", "Claude Code")]
    [DataRow("user@host", "Claude Code")]
    public void FiltersAgentTitlesLikeDefaultTabStrip(string title, string expected) =>
        Assert.AreEqual(expected, TabTitles.Format("t1", null, new("claude", "Claude Code"), true, TabTitles.Candidate(title)));

    [TestMethod]
    public async Task SavedTabsUseTerminalNamesAndLiveAgentTitlesNotLayoutOverrides()
    {
        using var p = new Peer();
        var open = p.Open();
        await p.Hello(docs: true);
        await p.Reply((await p.Request("events.subscribe")).Id, new { channel = 9, seq = 1, terminals = new object[] {
            new { address = "t1", state = "live", name = "Build", argv = new[] { "pwsh" } },
            new { address = "t2", state = "live", name = "Pi", status = new { app = "pi" }, title = "✳ Fix tests" },
            new { address = "t3", state = "live", name = "Review", status = new { app = "pi" }, title = "✳ Fix tests" },
            new { address = "t4", state = "live", argv = new[] { "tig" } }
        } });
        await using var s = await open;
        await p.Reply((await p.Request("doc.get")).Id, new { version = 1, value = new { schema = 1, spaces = new[] {
            new { id = "sp1", name = "Ignored", folder = "/saved/Project", terminals = new[] { "t1", "t2", "t3", "t4" } } } } });
        await p.Fence();
        var local = s.Directory.Machines.Single();
        var space = s.Directory.SpacesFor(local).Single();
        Assert.AreEqual("Project", space.DisplayName);
        CollectionAssert.AreEqual(new[] { "Build", "Fix tests", "Review", "Git Changes" },
            s.Directory.TerminalsIn(local, space).Select(t => t.Title).ToArray());
    }
}
