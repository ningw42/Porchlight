using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    static void PublishAgents(FakeMultiplexer mux, params (TerminalSessionId Session, AgentStatus Status)[] agents)
    {
        var live = mux.CurrentSnapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, live.Sessions.Values, [],
            agents.Select(a => new AgentSnapshot(a.Session, new("Pi", "pi"), a.Status))));
    }

    [TestMethod]
    public void RelativeAgentsWrapAcrossAllGroupsEvenWhenCollapsedAndHidden()
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (Left, AgentStatus.Idle), (Right, AgentStatus.Done),
            (Prompt, AgentStatus.Working), (WorkSession, AgentStatus.NeedsInput));
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var roster = new AgentRoster();
        var operations = ui.CreateOperations(selection, roster);
        operations.SetAgentGroupExpanded(AgentStatus.Done, false);
        operations.SetSidebarOpen(false);

        operations.SelectNextAgent();
        Assert.AreEqual(Right, selection.Focus);
        operations.SelectNextAgent();
        Assert.AreEqual(Prompt, selection.Focus);
        operations.SelectNextAgent();
        Assert.AreEqual(Left, selection.Focus);
        operations.SelectNextAgent();
        Assert.AreEqual(WorkSession, selection.Focus);
        operations.SelectPreviousAgent();
        Assert.AreEqual(Left, selection.Focus);
        Assert.IsFalse(ui.IsSidebarOpen);
        Assert.AreEqual(SidebarMode.Spaces, ui.CurrentSidebarMode);
        Assert.IsFalse(roster.Project(selection.Snapshot.Agents).Single(g => g.Status == AgentStatus.Done).IsExpanded);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void RelativeAgentsEnterAtTheRequestedEndWithoutAFocusedAgent(bool browse, bool previous)
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (Right, AgentStatus.Idle), (Left, AgentStatus.Working));
        using var selection = OpenSelection(mux, browse: browse);
        var operations = new RecordingWindowUI().CreateOperations(selection);
        Assert.AreEqual(browse ? null : WorkSession, selection.Focus);

        if (previous) operations.SelectPreviousAgent();
        else operations.SelectNextAgent();

        Assert.AreEqual(previous ? Right : Left, selection.Focus);
    }

    [TestMethod]
    public void RelativeAgentMatchesExactPaneSelectionAcrossMachinesBeforeUncovering() =>
        AssertAgentHandoff(WorkSession, static window => window.SelectNextAgent(),
            static () => new() { Card = new(), ReadyPane = Right, Machines = { [Remote] = false } },
            ["apply", "dismiss", "focus leaf", "other:9 True"]);

    [TestMethod]
    public void RelativeAgentMatchesExactPaneSelectionWithinASplit() =>
        AssertAgentHandoff(Left, static window => window.SelectPreviousAgent(),
            static () => new() { ReadyPane = Right }, ["apply", "focus leaf"]);

    static void AssertAgentHandoff(TerminalSessionId from, Action<WindowOperations> selectRelative,
        Func<RecordingWindowUI> createUI, string[] expectedEvents)
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (WorkSession, AgentStatus.NeedsInput), (Right, AgentStatus.Done), (Left, AgentStatus.Done));
        using var exact = OpenSelection(mux);
        using var relative = OpenSelection(mux);
        exact.FocusPane(from);
        relative.FocusPane(from);
        var exactUI = createUI();
        var relativeUI = createUI();

        exactUI.CreateOperations(exact).SelectPane(Right);
        selectRelative(relativeUI.CreateOperations(relative));

        Assert.AreEqual(Remote, relative.Machine);
        Assert.AreEqual(Lab, relative.Space);
        Assert.AreEqual(Build, relative.Tab);
        Assert.AreEqual(Right, relative.Focus);
        Assert.AreEqual(exactUI.Changes.Single(), relativeUI.Changes.Single());
        CollectionAssert.AreEqual(expectedEvents, relativeUI.Events);
        CollectionAssert.AreEqual(exactUI.Events, relativeUI.Events);
    }

    [TestMethod]
    public void RelativeAgentsFollowEachWindowsObservedOrderAfterACompletionIsRead()
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (Prompt, AgentStatus.Done), (Left, AgentStatus.Done),
            (WorkSession, AgentStatus.NeedsInput), (Right, AgentStatus.Working));
        using var first = OpenSelection(mux);
        using var second = OpenSelection(mux);
        var firstOperations = new RecordingWindowUI().CreateOperations(first);
        var secondOperations = new RecordingWindowUI().CreateOperations(second);
        firstOperations.SelectNextAgent();
        secondOperations.SelectNextAgent();
        Assert.AreEqual(Prompt, first.Focus);
        Assert.AreEqual(Prompt, second.Focus);

        PublishAgents(mux, (Prompt, AgentStatus.Idle), (Left, AgentStatus.Done),
            (WorkSession, AgentStatus.NeedsInput), (Right, AgentStatus.Working));
        first.Refresh();
        firstOperations.SelectNextAgent();
        Assert.AreEqual(WorkSession, first.Focus);
        secondOperations.SelectNextAgent(); // Still observing Prompt before Left when resolving the target.
        Assert.AreEqual(Left, second.Focus);
        Assert.AreEqual(WorkSession, first.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RelativeAgentFollowsTheMovedSessionThenEntersTheRemainingSingleton(bool previous)
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (WorkSession, AgentStatus.Done), (Prompt, AgentStatus.Working), (Right, AgentStatus.Idle));
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        var live = selection.Snapshot;
        var shell = live.FindTab(Shell)! with { SpaceId = Work };
        var work = live.FindSpace(Work)! with { Tabs = [live.FindTab(Editor)!, shell] };
        var lab = live.FindSpace(Lab)! with { Tabs = [live.FindTab(Build)!] };
        mux.Publish(live.Next(live.Capabilities, [Local with { Spaces = [work] }, Empty with { Spaces = [lab] }],
            live.Sessions.Values, [], [new(Left, new("Pi", "pi"), AgentStatus.Idle)]));

        operations.SelectNextAgent();
        Assert.AreEqual(Home, selection.Machine);
        Assert.AreEqual(Shell, selection.Tab);
        Assert.AreEqual(Prompt, selection.Focus);
        Assert.AreSame(mux.CurrentSnapshot, ui.Changes.Single().Snapshot);

        if (previous) operations.SelectPreviousAgent();
        else operations.SelectNextAgent();
        Assert.AreEqual(Left, selection.Focus);
    }

    [TestMethod]
    public void RelativeAgentReportsALostPaneInsteadOfSelectingASubstitute()
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (WorkSession, AgentStatus.Done), (Right, AgentStatus.Working), (Prompt, AgentStatus.Idle));
        using var selection = OpenSelection(mux);
        selection.BeginCreateTab(Work);
        var (ui, operations) = CoveredWindow(selection);
        RemoveShell(mux);
        PublishAgents(mux, (Right, AgentStatus.Working));

        operations.SelectPreviousAgent();

        CollectionAssert.AreEqual(new[] { WindowOperations.StaleSessionNotice }, ui.Events);
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Assert.IsNotNull(ui.Card);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RelativeAgentNoOpsPreserveThePendingLaunchAndCoveredPane(bool singleton)
    {
        var mux = NavigationCatalog();
        if (singleton) PublishAgents(mux, (WorkSession, AgentStatus.Working));
        using var selection = OpenSelection(mux);
        selection.BeginCreateTab(Work);
        var (ui, operations) = CoveredWindow(selection);

        operations.SelectNextAgent();
        operations.SelectPreviousAgent();

        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Assert.IsNotNull(ui.Card);
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod]
    public void RelativeAgentsIgnoreRenderFeedbackAndUnavailableWindows()
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (Right, AgentStatus.Working));
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        Navigate(ui.CreateOperations());
        ui.Rendering = () => Navigate(operations);
        operations.SetAgentGroupExpanded(AgentStatus.Working, false);
        ui.Rendering = null;
        ui.IsClosing = true;
        Navigate(operations);
        ui.IsClosing = false;
        Assert.AreEqual(WorkSession, selection.Focus);

        mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        Navigate(operations);
        selection.Refresh();
        Navigate(operations);

        Assert.IsNotNull(ui.Card);
        CollectionAssert.AreEqual(new[] { "Working False" }, ui.Events);

        static void Navigate(WindowOperations window)
        {
            window.SelectNextAgent();
            window.SelectPreviousAgent();
        }
    }
}
