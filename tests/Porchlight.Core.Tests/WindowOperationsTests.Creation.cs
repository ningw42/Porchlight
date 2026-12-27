using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    [TestMethod, DataRow(false), DataRow(true)]
    public void FailedLaunchRenderKeepsTheCardOpenAndLeavesRefusalForRefresh(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        operations.SelectSpace(new(Home, Work));
        ui.Rendering = () => throw new InvalidOperationException("Render failed");

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            Invoke(operations, mapped, static window => window.CreateTab()));
        ui.Deferred!();
        Assert.IsNotNull(ui.Card);
        Assert.IsFalse(operations.CanCreateTab);
        Assert.HasCount(1, mux.Requests);

        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Assert.AreEqual(new NoticeTransition.Show("Launch refused."), selection.Refresh().Notice);
        Assert.IsTrue(operations.CanCreateTab);
        Assert.AreEqual(WorkSession, selection.Focus);
    }

    static void CheckRemoteSpaceAndCurrentTabBlocked(WindowOperations operations, RecordingWindowUI ui, bool mapped)
    {
        Assert.IsFalse(operations.CanCreateSpace(Remote));
        Assert.IsFalse(operations.CanCreateTab);
        Invoke(operations, mapped, static window => window.CreateSpace(Remote));
        Invoke(operations, mapped, static window => window.CreateTab());
        Assert.IsEmpty(ui.Events);
        Assert.IsNotNull(ui.Card);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void NavigationPreventsLateCreationHandoffWithoutReleasingTheSharedSlot(bool mapped, bool newSpace)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        if (newSpace) Invoke(operations, mapped, static window => window.CreateSpace(Home));
        else Invoke(operations, mapped, static window => window.CreateTab());
        operations.SelectSpace(new(Remote, Lab));
        Assert.AreEqual(Prompt, selection.Focus);

        ui.Card = new();
        ui.Events.Clear();
        CheckRemoteSpaceAndCurrentTabBlocked(operations, ui, mapped);
        Assert.HasCount(1, mux.Requests);

        var live = selection.Snapshot;
        var space = newSpace ? new SpaceId("valley") : Work;
        var pane = new TerminalSessionId("brook");
        var tab = new TabSnapshot(new("grove"), space, "New", "New", new PaneNode(pane));
        var work = live.FindSpace(Work)!;
        var home = Local with { Spaces = newSpace ? [work, new(space, Home, "New", [tab])]
            : [work with { Tabs = [.. work.Tabs, tab] }] };
        mux.Publish(live.Next(live.Capabilities, [home, live.FindMachine(Remote)!],
            [.. live.Sessions.Values, new(pane, Home, "")], [], []));
        mux.Launch.SetResult(new CreateResult.Created(space, tab.Id));
        Assert.IsFalse(operations.CanCreateTab);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(selection.Refresh().TerminalView);
        Assert.AreEqual(Prompt, selection.Focus);
        Assert.IsTrue(operations.CanCreateTab);
        Assert.IsTrue(operations.CanCreateSpace(Remote));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CreationFollowsIndependentCapabilitiesAndDropsStaleTargets(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        var live = selection.Snapshot;
        mux.Publish(live.Next(new(false, true, false), live.Machines, live.Sessions.Values, [], []));
        selection.Refresh();
        Assert.IsTrue(operations.CanCreateTab);
        Assert.IsFalse(operations.CanCreateSpace(Remote));
        Invoke(operations, mapped, static window => window.CreateSpace(Remote));

        mux.Publish(selection.Snapshot.Next(new(true, false, false), live.Machines, live.Sessions.Values, [], []));
        selection.Refresh();
        Assert.IsTrue(operations.CanCreateSpace(Remote));
        Assert.IsFalse(operations.CanCreateTab);
        Invoke(operations, mapped, static window => window.CreateTab());

        selection.EnterSpace(Home);
        mux.Publish(selection.Snapshot.Next(live.Capabilities, [Local, Empty with { State = MachineState.Unavailable }],
            [new(WorkSession, Home, "")], [], []));
        selection.Refresh();
        Assert.IsTrue(operations.CanCreateSpace(Home));
        CheckRemoteSpaceAndCurrentTabBlocked(operations, ui, mapped);
        mux.Publish(selection.Snapshot.Next(live.Capabilities, [Local], [new(WorkSession, Home, "")], [], []));
        selection.Refresh();
        CheckRemoteSpaceAndCurrentTabBlocked(operations, ui, mapped);
        mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        selection.Refresh();
        selection.Dispose();
        CheckRemoteSpaceAndCurrentTabBlocked(operations, ui, mapped);
        Assert.IsEmpty(mux.Requests);
    }

    [TestMethod]
    public void CreationReadinessAndPendingRequestsAreLocalToEachWindowEvenDuringRender()
    {
        var mux = NavigationCatalog();
        using var first = OpenSelection(mux);
        using var second = OpenSelection(mux);
        second.FocusPane(Right);
        var (left, leftOperations) = CoveredWindow(first);
        var (right, rightOperations) = CoveredWindow(second);
        var leftCard = left.Card;
        var rightCard = right.Card;
        var createSpace = Map(leftOperations, static window => window.CreateSpace(Remote));

        left.SettingsReady = false;
        Assert.IsFalse(leftOperations.CanCreateTab);
        Assert.IsTrue(rightOperations.CanCreateTab);
        right.Rendering = () =>
        {
            Assert.AreSame(leftCard, left.Card);
            Assert.IsFalse(rightOperations.CanCreateSpace(Remote));
            left.SettingsReady = true;
            Assert.IsTrue(leftOperations.CanCreateSpace(Remote));
            Press(createSpace);
            Assert.AreSame(rightCard, right.Card);
        };

        rightOperations.CreateTab();

        Assert.HasCount(2, mux.Requests);
        Assert.AreEqual(Lab, mux.Requests[0].Space);
        Assert.AreEqual(Right, mux.Requests[0].Hint);
        Assert.AreEqual(Remote, mux.Requests[1].Machine);
        Assert.AreEqual(WorkSession, mux.Requests[1].Hint);
        Assert.AreEqual(WorkSession, first.Focus);
        Assert.AreEqual(Right, second.Focus);
        AssertLaunchRenderedBeforeDismissal(left);
        AssertLaunchRenderedBeforeDismissal(right);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void NavigationRendersLiveCreationControlsButCannotLaunchFromRenderFeedback(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        ui.Rendering = () =>
        {
            Assert.IsTrue(operations.CanCreateSpace(Home));
            Assert.IsTrue(operations.CanCreateTab);
            Invoke(operations, mapped, static window => window.CreateSpace(Home));
            Invoke(operations, mapped, static window => window.CreateTab());
        };

        operations.SelectSpace(new(Remote, Lab));

        Assert.AreEqual(Lab, selection.Space);
        Assert.IsEmpty(mux.Requests);
        CollectionAssert.AreEqual(new[] { "apply" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CreationRechecksLaunchSettingsAndShutdownAfterShowingTheControls(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        Assert.IsTrue(operations.CanCreateSpace(Remote));
        Assert.IsTrue(operations.CanCreateTab);

        ui.SettingsReady = false;
        CheckRemoteSpaceAndCurrentTabBlocked(operations, ui, mapped);
        ui.SettingsReady = true;
        Assert.IsTrue(operations.CanCreateSpace(Remote));
        Assert.IsTrue(operations.CanCreateTab);
        ui.IsClosing = true;
        CheckRemoteSpaceAndCurrentTabBlocked(operations, ui, mapped);
        Assert.IsEmpty(mux.Requests);
    }

    static void AssertLaunchRenderedBeforeDismissal(RecordingWindowUI ui)
    {
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(ui.Changes.Single().TerminalView);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CreatingATabUsesTheSelectedSpaceAndFocusedSplitPaneAtInvocation(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        Assert.IsTrue(operations.CanCreateTab);
        selection.FocusPane(Right);

        Invoke(operations, mapped, static window => window.CreateTab());

        var request = mux.Requests.Single();
        Assert.IsNull(request.Machine);
        Assert.AreEqual(Lab, request.Space);
        Assert.AreEqual(Right, request.Hint);
        Assert.AreEqual(Right, selection.Focus);
        Assert.IsFalse(operations.CanCreateTab);
        AssertLaunchRenderedBeforeDismissal(ui);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CreatingASpaceUsesTheChosenMachineWithoutLeavingTheSourcePane(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        Assert.IsTrue(operations.CanCreateSpace(Remote));
        Assert.IsEmpty(mux.Requests);

        Invoke(operations, mapped, static window => window.CreateSpace(Remote));

        var request = mux.Requests.Single();
        Assert.AreEqual(Remote, request.Machine);
        Assert.IsNull(request.Space);
        Assert.AreEqual(WorkSession, request.Hint);
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsFalse(operations.CanCreateSpace(Home));
        AssertLaunchRenderedBeforeDismissal(ui);
    }
}
