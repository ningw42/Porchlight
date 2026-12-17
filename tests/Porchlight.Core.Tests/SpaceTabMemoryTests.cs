using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class SpaceTabMemoryTests
{
    static readonly Machine Local = new("core-a", "host", "connected", true);
    static readonly Machine Remote = new("core-b", "studio", "connected", false);
    static readonly TerminalSpace Work = new("sp1", "Work");
    static LiveTerminal[] Tabs(Machine machine, TerminalSpace space, params string[] ids) =>
        ids.Select(id => new LiveTerminal(machine, id, null, space)).ToArray();

    [TestMethod]
    public void RestoreTheLastChoiceOrTheFirstLiveTabInStripOrder()
    {
        var memory = new SpaceTabMemory();
        TerminalRef? Enter(params string[] ids) => memory.Enter(Local, Work, Tabs(Local, Work, ids));
        var first = new TerminalRef(Local.Id, "t3");
        Assert.AreEqual(first, Enter("t3", "t2"));
        Assert.AreEqual(first, Enter("t1", "t2", "t3"));
        var choice = new TerminalRef(Local.Id, "t2");
        memory.Remember(Work, choice);
        Assert.AreEqual(choice, memory.Enter(Local, Work with { DisplayName = "Renamed" }, Tabs(Local, Work, "t1", "t2")));
        Assert.AreEqual(new TerminalRef(Local.Id, "t1"), Enter("t1", "t3"));
        Assert.IsNull(Enter());
        Assert.AreEqual(first, Enter("t3", "t1"));
    }

    [TestMethod]
    public void ChoicesBelongToTheWindowCoreAndSpaceNotTheAliasOrCaption()
    {
        var memory = new SpaceTabMemory();
        var choice = new TerminalRef(Remote.Id, "t2");
        memory.Remember(Work, choice);
        var other = new TerminalSpace("sp2", "Work");
        var local = new TerminalRef(Local.Id, "t3");
        memory.Remember(other, local);
        Assert.AreEqual(new TerminalRef(Local.Id, "t1"), memory.Enter(Local, Work, Tabs(Local, Work, "t1", "t2", "t3")));
        Assert.AreEqual(local, memory.Enter(Local, other, Tabs(Local, other, "t1", "t3")));
        Assert.AreEqual(new TerminalRef(Remote.Id, "t1"), memory.Enter(Remote, other, Tabs(Remote, other, "t1", "t2")));
        var renamed = Remote with { Name = "lab" };
        Assert.AreEqual(choice, memory.Enter(renamed, Work, Tabs(renamed, Work, "t1", "t2")));
        var replacement = Remote with { Id = "replacement" };
        Assert.AreEqual(new TerminalRef(replacement.Id, "t1"), memory.Enter(replacement, Work, Tabs(replacement, Work, "t1", "t2")));
        Assert.AreEqual(new TerminalRef(Remote.Id, "t1"), new SpaceTabMemory().Enter(Remote, Work, Tabs(Remote, Work, "t1", "t2")));
    }
}
