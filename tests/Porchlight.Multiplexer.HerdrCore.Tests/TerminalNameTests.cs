using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class TerminalNameTests
{
    [TestMethod]
    public async Task ForegroundRoundTripUsesArgvAndNeverUsesTheOscTitleOfANonAgent()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            new { address = "t1", state = "live", labels = Peer.Labels, argv = new[] { @"C:\bin\pwsh.exe" }, title = "OSC is not the program" },
            new { address = "studio/t1", state = "live", labels = Peer.Labels, foreground = new { argv = new[] { "/bin/tig" } } }], docs: false, remote: true);
        string Title(string address = "t1") => s.Directory.Terminals.Single(t => t.Address == address).Title;
        Assert.AreEqual("pwsh", Title()); Assert.AreEqual("Git Changes", Title("studio/t1"));
        await p.TerminalEvent(81, "t1", "foreground", new { name = "ignored", argv = new[] { @"C:\Tools\LAZYGIT.EXE" } });
        Assert.AreEqual("Git Changes", Title());
        await p.TerminalEvent(80, "t1", "foreground", null); Assert.AreEqual("Git Changes", Title());
        await p.TerminalEvent(82, "t1", "foreground", null); Assert.AreEqual("pwsh", Title());
        Assert.AreEqual("Git Changes", Title("studio/t1"));
    }

    [TestMethod]
    public async Task RootAgentReportEnablesTheLiveTitleAndClearingItRestoresTheCurrentProgram()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([new { address = "t1", state = "live", labels = Peer.Labels, argv = new[] { "bash" },
            status = new { app = "claude-code", title = "Not the terminal title" }, title = "✳ Fix tests" }], docs: false);
        string Title() => s.Directory.Terminals.Single().Title;
        Assert.AreEqual("Fix tests", Title());
        await p.TerminalEvent(81, "t1", "title", new { title = "✻ ~/checkout" }); Assert.AreEqual("Claude Code", Title());
        await p.TerminalEvent(82, "t1", "title", new { title = "[ ! ] Update README" }); Assert.AreEqual("Update README", Title());
        await p.TerminalEvent(83, "t1", "foreground", new { argv = new[] { "gitui" } }); Assert.AreEqual("Update README", Title());
        await p.TerminalEvent(84, "t1", "status", new { status = (object?)null, records = new[] { new { app = "pi" } } });
        Assert.AreEqual("Git Changes", Title());
        await p.TerminalEvent(85, "t1", "status", new { status = new { app = "pi" } }); Assert.AreEqual("Update README", Title());
        await p.TerminalEvent(86, "t1", "title", new { title = "" }); Assert.AreEqual("Pi", Title());
    }

    [TestMethod]
    [DataRow("⠹ [topic] Review", "[topic] Review")]
    [DataRow("✻ [ . ] Ready", "Ready")]
    [DataRow("  π ⠇ Plan", "π ⠇ Plan")]
    [DataRow("π ⠇ Plan", "π Plan")]
    [DataRow("✓ “Opening quote”", "“Opening quote”")]
    [DataRow("💡 𐐀 topic", "𐐀 topic")]
    [DataRow("t1", "Claude Code")]
    [DataRow("Invalid\nTitle", "Claude Code")]
    [DataRow("   ", "Claude Code")]
    [DataRow("CLAUDE", "Claude Code")]
    [DataRow(@"✻ C:\work", "Claude Code")]
    [DataRow("✓ /work", "Claude Code")]
    [DataRow("user@host", "Claude Code")]
    public async Task FiltersAgentTitlesLikeDefaultTabStrip(string title, string expected)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([new { address = "t1", state = "live", labels = Peer.Labels, status = new { app = "claude" }, title }], docs: false);
        Assert.AreEqual(expected, s.Directory.Terminals.Single().Title);
    }

    [TestMethod]
    public async Task SavedTabsUseTerminalNamesAndLiveAgentTitlesNotLayoutOverrides()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([
            new { address = "t1", state = "live", name = "Build", argv = new[] { "pwsh" } },
            new { address = "t2", state = "live", name = "Pi", status = new { app = "pi" }, title = "✳ Fix tests" },
            new { address = "t3", state = "live", name = "Review", status = new { app = "pi" }, title = "✳ Fix tests" },
            new { address = "t4", state = "live", argv = new[] { "tig" } }
        ], docs: true);
        await p.ReplyLayout(new { id = "sp1", name = "Ignored", folder = "/saved/Project", terminals = new[] { "t1", "t2", "t3", "t4" } });
        await p.Fence();
        var local = s.Directory.Machines.Single();
        var space = s.Directory.SpacesFor(local).Single();
        Assert.AreEqual("Project", space.DisplayName);
        CollectionAssert.AreEqual(new[] { "Build", "Fix tests", "Review", "Git Changes" },
            s.Directory.TerminalsIn(local, space).Select(t => t.Title).ToArray());
    }
}
