using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public class AgentRosterTests
{
    static readonly ProgramIdentity Pi = new("Pi", "pi"), Codex = new("Codex", "codex");

    [TestMethod]
    public void CollapseFollowsTheStateAcrossMovesAndEmptyRostersOnlyInThisWindow()
    {
        var roster = new AgentRoster();
        var working = new AgentSnapshot(new("first"), Pi, AgentStatus.Working);
        var idle = new AgentSnapshot(new("second"), Pi, AgentStatus.Idle);
        roster.SetExpanded(AgentStatus.Working, false);
        var groups = roster.Project([idle, working]);
        Assert.AreEqual(2, groups.Count);
        Assert.IsFalse(groups[0].IsExpanded);
        Assert.IsTrue(groups[1].IsExpanded);

        var together = roster.Project([idle with { Status = AgentStatus.Working }, working]).Single();
        Assert.AreEqual(2, together.Count);
        Assert.IsFalse(together.IsExpanded);
        Assert.IsEmpty(roster.Project([]));
        Assert.IsFalse(roster.Project([working]).Single().IsExpanded);
        Assert.IsTrue(new AgentRoster().Project([working]).Single().IsExpanded);

        roster.Toggle(AgentStatus.Working);
        Assert.IsTrue(roster.Project([working]).Single().IsExpanded);
        roster.Toggle(AgentStatus.Idle);
        Assert.IsFalse(roster.Project([idle]).Single().IsExpanded);
    }

    [TestMethod]
    public void GroupsStartExpandedInPriorityOrderWithAdapterOrderWithinEachState()
    {
        AgentSnapshot[] agents = [
            new(new("z"), Pi, AgentStatus.Idle),
            new(new("y"), Pi, AgentStatus.Working),
            new(new("x"), Pi, AgentStatus.Done),
            new(new("w"), Pi, AgentStatus.NeedsInput, InputRequest.Auth),
            new(new("a"), Codex, AgentStatus.Done),
            new(new("b"), Codex, AgentStatus.Idle),
            new(new("c"), Codex, AgentStatus.NeedsInput),
            new(new("d"), Codex, AgentStatus.Working)
        ];

        var groups = new AgentRoster().Project(agents);

        Assert.AreEqual(4, groups.Count);
        Check(groups[0], AgentStatus.NeedsInput, "Needs input", agents[3], agents[6]);
        Check(groups[1], AgentStatus.Done, "Done", agents[2], agents[4]);
        Check(groups[2], AgentStatus.Working, "Working", agents[1], agents[7]);
        Check(groups[3], AgentStatus.Idle, "Idle", agents[0], agents[5]);

        static void Check(AgentGroup group, AgentStatus status, string label, params AgentSnapshot[] members)
        {
            Assert.AreEqual(status, group.Status);
            Assert.AreEqual(label, group.Label);
            Assert.IsTrue(group.IsExpanded);
            Assert.AreEqual(2, group.Count);
            CollectionAssert.AreEqual(members, group.Members.ToArray());
        }
    }
}
