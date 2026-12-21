using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class LayoutNodeTests
{
    static PaneNode Pane(string id) => new(new(id));
    static SplitNode Split(LayoutNode first, LayoutNode second) => new(SplitDirection.Vertical, 0.5, first, second);

    [TestMethod]
    public void LayoutsAreValidBeforeBeingAddedToATab()
    {
        var a = Pane("a");
        var b = Pane("b");
        Assert.Throws<ArgumentException>(() => new PaneNode(default));
        foreach (var ratio in new[] { -0.5, 0, 1, 1.2, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => new SplitNode(SplitDirection.Horizontal, ratio, a, b));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SplitNode((SplitDirection)99, 0.4, a, b));
        Assert.Throws<ArgumentNullException>(() => Split(null!, b));
        Assert.Throws<ArgumentNullException>(() => Split(a, null!));
        Assert.Throws<ArgumentNullException>(() => a.FindSurvivingSibling(b.SessionId, null!));
    }

    [TestMethod]
    public void SiblingSearchClimbsTheOldSplitsAndUsesTheFirstSurvivorInBranchOrder()
    {
        var old = Split(Pane("a"), Split(Split(Pane("b"), Pane("c")), Split(Pane("d"), Pane("e"))));
        Assert.AreEqual(new TerminalSessionId("a"), old.FirstPane());
        CollectionAssert.AreEqual(new[] { "a", "b", "c", "d", "e" }, old.Panes().Select(id => id.Value).ToArray());
        Assert.IsTrue(old.Contains(new("e")));
        Assert.IsFalse(old.Contains(new("x")));
        Check("c", "b", Split(Pane("a"), Split(Pane("d"), Pane("b"))));
        Check("b", "d", Split(Pane("e"), Pane("d")));
        Check("b", "e", Split(Pane("a"), Pane("e")));
        Check("d", "c", Split(Pane("a"), Pane("c")));
        Check("e", "a", Pane("a"));
        Check("a", null, Pane("new"));
        Check("absent", null, Pane("a"));

        void Check(string departed, string? expected, LayoutNode live) =>
            Assert.AreEqual(expected, old.FindSurvivingSibling(new(departed), live)?.Value);
    }

    [TestMethod]
    public void DeeplyNestedLayoutsDoNotRequireTheCallStack()
    {
        LayoutNode layout = Pane("first");
        for (int i = 0; i < 20_000; i++) layout = Split(layout, Pane(i.ToString()));
        Assert.AreEqual(new TerminalSessionId("first"), layout.FirstPane());
        Assert.IsTrue(layout.Contains(new("first")));
        Assert.AreEqual(20_001, layout.Panes().Count());
        Assert.AreEqual("19999", layout.FindSurvivingSibling(new("first"), Pane("19999"))?.Value);
    }
}
