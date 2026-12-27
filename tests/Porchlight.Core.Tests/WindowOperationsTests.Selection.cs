using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    static readonly SpaceId Lab = new("sky");
    static readonly TabId Build = new("orange"), Shell = new("lake");
    static readonly TerminalSessionId Left = new("fork"), Right = new("leaf"), Prompt = new("sand");

    static FakeMultiplexer NavigationCatalog()
    {
        var split = new SplitNode(SplitDirection.Vertical, .5, new PaneNode(Left), new PaneNode(Right));
        var lab = new SpaceSnapshot(Lab, Remote, "Lab",
            [new(Shell, Lab, "Shell", "Shell", new PaneNode(Prompt)), new(Build, Lab, "Build", "Build", split)]);
        return new(MultiplexerSnapshot.Connecting(0).Next(new(true, true, true),
            [Local, Empty with { Spaces = [lab] }],
            [new(WorkSession, Home, ""), new(Left, Remote, ""), new(Right, Home, ""), new(Prompt, Remote, "")], [], []));
    }

    static void RemoveShell(FakeMultiplexer mux)
    {
        var live = mux.CurrentSnapshot;
        var lab = live.FindSpace(Lab)! with { Tabs = [live.FindTab(Build)!] };
        mux.Publish(live.Next(live.Capabilities, [Local, Empty with { Spaces = [lab] }],
            live.Sessions.Values.Where(session => session.Id != Prompt), [], []));
    }

    static WindowSelection OpenSelection(FakeMultiplexer? mux = null, FakeTimeProvider? clock = null, bool browse = false)
    {
        var selection = new WindowSelection(mux ?? NavigationCatalog(), clock ?? new FakeTimeProvider(), () => { }, browse);
        selection.Refresh();
        return selection;
    }

    static (RecordingWindowUI, WindowOperations) CoveredWindow(WindowSelection selection)
    {
        var ui = new RecordingWindowUI { Card = new() };
        return (ui, ui.CreateOperations(selection));
    }

    static void Invoke(WindowOperations operations, bool mapped, Action<WindowOperations> action)
    {
        if (mapped) Press(Map(operations, action));
        else action(operations);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void SelectingASpaceRestoresItsRememberedPaneBeforeUncoveringIt(bool mapped)
    {
        using var selection = OpenSelection();
        selection.FocusPane(Right);
        selection.EnterSpace(Home, Work);
        var (ui, operations) = CoveredWindow(selection);

        Invoke(operations, mapped, static window => window.SelectSpace(new(Remote, Lab)));

        Assert.AreEqual(Remote, selection.Machine);
        Assert.AreEqual(Build, selection.Tab);
        var selected = Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView);
        Assert.AreEqual(Right, selected.Pane);
        Assert.AreEqual(HandoffFocus.FromSelection, selected.Focus);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void AStaleSpaceCannotDeselectTheCurrentSpaceOrDisarmItsLaunch(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.BeginCreateTab(Work);
        var (ui, operations) = CoveredWindow(selection);
        var lab = selection.Snapshot.FindSpace(Lab)!;
        var moved = Local with { Spaces = [.. Local.Spaces, lab with { MachineId = Home }] };
        mux.Publish(selection.Snapshot.Next(default, [moved, Empty], selection.Snapshot.Sessions.Values, [], []));
        selection.Refresh();

        Invoke(operations, mapped, static window => window.SelectSpace(new(Remote, Lab)));
        Invoke(operations, mapped, static window => window.SelectSpace(new(Home, new("gone"))));
        Invoke(operations, mapped, static window => window.SelectSpace(new(new("gone"), Work)));

        Assert.IsEmpty(ui.Events);
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsTrue(selection.AwaitingCreatedSelection);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void InvokingTheBrowsedSpaceDefersDismissalWithoutSelectingATab(bool mapped)
    {
        using var selection = OpenSelection(browse: true);
        var (ui, operations) = CoveredWindow(selection);

        Invoke(operations, mapped, static window => window.SelectSpace(new(Home, Work)));
        Assert.IsNull(selection.Tab);
        Assert.IsEmpty(ui.Changes);
        Assert.IsNotNull(ui.Card);
        var replacement = ui.Card = new();
        ui.Deferred!();
        Assert.AreSame(replacement, ui.Card);

        Invoke(operations, mapped, static window => window.SelectSpace(new(Home, Work)));
        ui.Deferred!();
        CollectionAssert.AreEqual(new[] { "defer", "defer", "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReselectingTheSpaceDuringLaunchAppliesOnceAndDefersOnlyTheHandoff(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.BeginCreateSpace(Remote);
        var (ui, operations) = CoveredWindow(selection);

        Invoke(operations, mapped, static window => window.SelectSpace(new(Home, Work)));

        Assert.IsTrue(selection.IsCreating);
        Assert.IsFalse(selection.AwaitingCreatedSelection);
        Assert.AreEqual(WorkSession, Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView).Pane);
        CollectionAssert.AreEqual(new[] { "apply", "defer" }, ui.Events);
        ui.Deferred!();
        Assert.IsNull(ui.Card);
        mux.Launch.SetResult(new CreateResult.Created(Lab, Build));
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(selection.Refresh().TerminalView);
        Assert.AreEqual(WorkSession, selection.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void OnlyDeselectingTheCurrentRowLeavesItsMachineWithoutASpace(bool mapped)
    {
        using var selection = OpenSelection();
        var (ui, operations) = CoveredWindow(selection);

        Invoke(operations, mapped, static window => window.DeselectSpace(new(Remote, Lab)));
        Invoke(operations, mapped, static window => window.DeselectSpace(new(Remote, Work)));
        Assert.IsEmpty(ui.Events);
        Invoke(operations, mapped, static window => window.DeselectSpace(new(Home, Work)));

        Assert.AreEqual(Home, selection.Machine);
        Assert.IsNull(selection.Space);
        Assert.IsNull(selection.Focus);
        Assert.IsInstanceOfType<TerminalViewTransition.Clear>(ui.Changes.Single().TerminalView);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void SelectingATabRestoresItsSplitPaneBeforeDismissingTheCard(bool mapped)
    {
        using var selection = OpenSelection();
        selection.FocusPane(Right);
        selection.ChooseTab(Shell);
        var (ui, operations) = CoveredWindow(selection);

        Invoke(operations, mapped, static window => window.SelectTab(new(Remote, Lab, Build)));

        Assert.AreEqual(Right, selection.Focus);
        Assert.AreEqual(Right, Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView).Pane);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void OnlyALiveTabOnTheCurrentStripCanInterruptAPendingLaunch(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.FocusPane(Right);
        selection.BeginCreateTab(Lab);
        var (ui, operations) = CoveredWindow(selection);
        var before = selection.Snapshot;
        var moved = before.FindTab(Shell)! with { SpaceId = Work };
        var work = before.FindSpace(Work)!;
        var lab = before.FindSpace(Lab)!;
        mux.Publish(before.Next(before.Capabilities,
            [Local with { Spaces = [work with { Tabs = [.. work.Tabs, moved] }] },
             Empty with { Spaces = [lab with { Tabs = [before.FindTab(Build)!] }] }], before.Sessions.Values, [], []));
        selection.Refresh();

        Invoke(operations, mapped, static window => window.SelectTab(new(Remote, Lab, Shell)));
        Invoke(operations, mapped, static window => window.SelectTab(new(Home, Work, Shell)));
        Invoke(operations, mapped, static window => window.SelectTab(new(Home, Lab, Build)));
        Invoke(operations, mapped, static window => window.SelectTab(new(Remote, Lab, new("gone"))));

        Assert.IsEmpty(ui.Events);
        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Assert.AreEqual(Right, selection.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReselectingATabDisarmsLaunchFeedbackOnceWithoutRemounting(bool mapped)
    {
        var mux = NavigationCatalog();
        var clock = new FakeTimeProvider();
        using var selection = OpenSelection(mux, clock);
        selection.FocusPane(Right);
        selection.BeginCreateTab(Lab);
        clock.Advance(TimeSpan.FromSeconds(10));
        selection.Refresh();
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);

        Invoke(operations, mapped, static window => window.SelectTab(new(Remote, Lab, Build)));
        Assert.IsTrue(selection.IsCreating);
        Assert.IsFalse(selection.AwaitingCreatedSelection);
        ui.Card = new();
        Invoke(operations, mapped, static window => window.SelectTab(new(Remote, Lab, Build)));

        var change = ui.Changes.Single();
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(change.TerminalView);
        Assert.AreEqual(new NoticeTransition.Clear(WindowSelection.CreationSlowNotice), change.Notice);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
        mux.Launch.SetResult(new CreateResult.Created(Lab, Shell));
        selection.Refresh();
        Assert.AreEqual(Right, selection.Focus);
    }

    [TestMethod]
    public void FailedNavigationDoesNotUncoverThePaneOrReplayRenderFeedback()
    {
        using var selection = OpenSelection();
        var (ui, operations) = CoveredWindow(selection);
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            operations.SelectNextTab();
            operations.SelectPreviousSpace();
            operations.SelectTab(new(Remote, Lab, Build));
            throw new InvalidOperationException("Render failed");
        };

        Assert.ThrowsExactly<InvalidOperationException>(() => operations.SelectSpace(new(Remote, Lab)));
        Assert.IsEmpty(ui.Events);
        Assert.IsNotNull(ui.Card);
        Assert.AreEqual(Prompt, selection.Focus);

        operations.SelectTab(new(Remote, Lab, Build));
        Assert.AreEqual(Left, selection.Focus);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void ReselectionClearsOnlyTheLaunchRefusalEvenWhenBrowsing(bool mapped, bool browse)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux, browse: browse);
        selection.BeginCreateTab(Work);
        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Assert.AreEqual(new NoticeTransition.Show("Launch refused."), selection.Refresh().Notice);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);

        if (browse) Invoke(operations, mapped, static window => window.SelectSpace(new(Home, Work)));
        else Invoke(operations, mapped, static window => window.SelectTab(new(Home, Work, Editor)));

        var change = ui.Changes.Single();
        Assert.AreEqual(new NoticeTransition.Clear("Launch refused."), change.Notice);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(change.TerminalView);
        Assert.AreEqual(browse ? null : WorkSession, selection.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ClosingOneWindowOrEndingItsSelectionRejectsEvenDeferredNavigation(bool closing)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        operations.SelectSpace(new(Home, Work));
        if (closing) ui.IsClosing = true;
        else
        {
            mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
            selection.Refresh();
            selection.Dispose();
        }

        ui.Deferred!();
        operations.SelectNextSpace();
        operations.SelectPreviousTab();
        operations.SelectTab(new(Home, Work, Editor));
        operations.DeselectSpace(new(Home, Work));
        Press(Map(operations, static window => window.SelectSpace(new(Remote, Lab))));

        CollectionAssert.AreEqual(new[] { "defer" }, ui.Events);
        Assert.AreEqual(closing ? WorkSession : null, selection.Focus);
    }

    [TestMethod]
    public void NavigationInAnotherWindowIsNotRenderFeedback()
    {
        var mux = NavigationCatalog();
        using var first = OpenSelection(mux);
        using var second = OpenSelection(mux);
        var (left, leftOperations) = CoveredWindow(first);
        var (right, rightOperations) = CoveredWindow(second);
        var keys = Map(rightOperations, static window => window.SelectSpace(new(Remote, Lab)));
        left.Rendering = () => Press(keys);

        leftOperations.DeselectSpace(new(Home, Work));

        Assert.IsNull(first.Space);
        Assert.AreEqual(Prompt, second.Focus);
        Assert.IsInstanceOfType<TerminalViewTransition.Clear>(left.Changes.Single().TerminalView);
        Assert.IsInstanceOfType<TerminalViewTransition.Select>(right.Changes.Single().TerminalView);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, left.Events);
        CollectionAssert.AreEqual(left.Events, right.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReselectingATabBeforeLaunchFeedbackDisarmsTheHandoffWithoutRendering(bool mapped)
    {
        using var selection = OpenSelection();
        selection.FocusPane(Right);
        selection.BeginCreateTab(Lab);
        var (ui, operations) = CoveredWindow(selection);

        Invoke(operations, mapped, static window => window.SelectTab(new(Remote, Lab, Build)));

        Assert.IsTrue(selection.IsCreating);
        Assert.IsFalse(selection.AwaitingCreatedSelection);
        Assert.AreEqual(Right, selection.Focus);
        Assert.IsEmpty(ui.Changes);
        CollectionAssert.AreEqual(new[] { "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RetryingTheSameDestinationAfterAFailedRenderAppliesBeforeUncoveringIt(bool tab)
    {
        using var selection = OpenSelection();
        if (tab) selection.EnterSpace(Remote, Lab);
        var (ui, operations) = CoveredWindow(selection);
        ui.Rendering = () => throw new InvalidOperationException("Render failed");
        void Navigate()
        {
            if (tab) operations.SelectTab(new(Remote, Lab, Build));
            else operations.SelectSpace(new(Remote, Lab));
        }

        Assert.ThrowsExactly<InvalidOperationException>(Navigate);
        Assert.IsEmpty(ui.Events);
        Assert.IsNotNull(ui.Card);
        ui.Rendering = null;
        Navigate();

        var selected = Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView);
        Assert.AreEqual(tab ? Left : Prompt, selected.Pane);
        if (!tab) ui.Deferred!();
        CollectionAssert.AreEqual(tab ? new[] { "apply", "dismiss" } : new[] { "apply", "defer", "dismiss" }, ui.Events);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(selection.Refresh().TerminalView);
    }

    [TestMethod]
    public void AnEarlierDeferredDismissalCannotUncoverAFailedNavigation()
    {
        using var selection = OpenSelection();
        var (ui, operations) = CoveredWindow(selection);
        operations.SelectSpace(new(Home, Work));
        ui.Rendering = () => throw new InvalidOperationException("Render failed");

        Assert.ThrowsExactly<InvalidOperationException>(() => operations.SelectSpace(new(Remote, Lab)));
        ui.Deferred!();

        Assert.IsNotNull(ui.Card);
        CollectionAssert.AreEqual(new[] { "defer" }, ui.Events);
    }

    [TestMethod]
    public void AnUnrenderedDestinationCannotMountAfterItsTabDisappears()
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        ui.Rendering = () => throw new InvalidOperationException("Render failed");
        Assert.ThrowsExactly<InvalidOperationException>(() => operations.SelectSpace(new(Remote, Lab)));

        RemoveShell(mux);

        Assert.IsInstanceOfType<TerminalViewTransition.Clear>(selection.Refresh().TerminalView);
        Assert.IsNull(selection.Tab);
        Assert.IsNotNull(ui.Card);
    }

    [TestMethod]
    public void NavigationAndSidebarRenderingRejectEachOthersFeedbackWithoutDisablingControls()
    {
        var agent = new AgentSnapshot(WorkSession, new("Pi", "pi"), AgentStatus.Working);
        using var selection = OpenSelection(Catalog(agent));
        var ui = new RecordingWindowUI { Machines = { [Home] = true } };
        var roster = new AgentRoster();
        var operations = ui.CreateOperations(selection, roster);
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            Assert.IsTrue(operations.CanSetSidebarOpen);
            Assert.IsTrue(operations.CanSelectSidebarMode);
            operations.SetSidebarOpen(false);
            operations.SelectSidebarMode(SidebarMode.Agents);
            operations.SetMachineGroupExpanded(Home, false);
            operations.SetAgentGroupExpanded(AgentStatus.Working, false);
        };

        operations.DeselectSpace(new(Home, Work));
        CollectionAssert.AreEqual(new[] { "apply" }, ui.Events);
        Assert.IsTrue(roster.Project([agent]).Single().IsExpanded);

        ui.Rendering = () => operations.SelectSpace(new(Home, Work));
        operations.SetMachineGroupExpanded(Home, false);
        Assert.IsNull(selection.Space);
        CollectionAssert.AreEqual(new[] { "apply", "local/7 False" }, ui.Events);
    }
}
