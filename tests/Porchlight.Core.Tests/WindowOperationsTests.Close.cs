using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    static void ExpectFocusBeforeClose(RecordingWindowUI ui, FakeMultiplexer mux, TabId tab)
    {
        ui.CapturingCloseFocus = () => Assert.IsEmpty(mux.Closes);
        ui.Rendering = () => Assert.AreEqual(tab, mux.Closes.Keys.Single());
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ClosingTheSelectedTabCapturesFocusBeforeTheRequestAndKeepsTheCard(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        var card = ui.Card;
        ExpectFocusBeforeClose(ui, mux, Editor);

        Invoke(operations, mapped, static window => window.CloseTab(new(Home, Work, Editor)));

        CollectionAssert.AreEqual(new[] { "close focus", "apply" }, ui.Events);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(ui.Changes.Single().TerminalView);
        Assert.AreSame(card, ui.Card);
        Assert.AreEqual(WorkSession, selection.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ClosingABackgroundTabLeavesTheSelectedSplitPaneAndFocusAlone(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.FocusPane(Right);
        var (ui, operations) = CoveredWindow(selection);

        Invoke(operations, mapped, static window => window.CloseTab(new(Remote, Lab, Shell)));

        Assert.AreEqual(Shell, mux.Closes.Keys.Single());
        CollectionAssert.AreEqual(new[] { "apply" }, ui.Events);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(ui.Changes.Single().TerminalView);
        Assert.AreEqual(Right, selection.Focus);
    }

    static readonly SpaceId Archive = new("dunes");

    [TestMethod, DataRow(false), DataRow(true)]
    public void AStaleCloseCannotFollowAMovedTabOrFallBackToTheCurrentOne(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        var before = selection.Snapshot;
        var editor = before.FindTab(Editor)! with { SpaceId = Archive };
        var home = Local with { Spaces = [new(Archive, Home, "Archive", [editor])] };
        mux.Publish(before.Next(before.Capabilities, [home, before.FindMachine(Remote)!], before.Sessions.Values, [], []));
        selection.Refresh();
        Assert.AreEqual(Archive, selection.Space);
        Assert.AreEqual(Editor, selection.Tab);

        Reject(static window => window.CloseTab(new(Home, Work, Editor)));
        Reject(static window => window.CloseTab(new(Remote, Archive, Editor)));
        Reject(static window => window.CloseTab(new(Remote, Lab, Shell)));
        Reject(static window => window.CloseTab(new(Home, Archive, Shell)));
        Reject(static window => window.CloseTab(new(Home, Archive, new("gone"))));

        void Reject(Action<WindowOperations> close)
        {
            Invoke(operations, mapped, close);
            Assert.IsEmpty(mux.Closes);
            Assert.IsEmpty(ui.Events);
        }
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CloseCurrentTabResolvesAtInvocationAndSharesPendingClosesWithTheGlyph(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux, browse: true);
        var (ui, operations) = CoveredWindow(selection);
        ExpectFocusBeforeClose(ui, mux, Build);
        var current = Map(operations, static window => window.CloseCurrentTab());
        void CloseCurrent()
        {
            if (mapped) Press(current);
            else operations.CloseCurrentTab();
        }

        CloseCurrent();
        Assert.IsEmpty(mux.Closes);
        Assert.IsEmpty(ui.Events);
        selection.FocusPane(Right);
        Assert.IsTrue(operations.CanCloseTab(new(Remote, Lab, Build)));
        CloseCurrent();
        Assert.IsFalse(operations.CanCloseTab(new(Remote, Lab, Build)));
        CloseCurrent();
        Invoke(operations, mapped, static window => window.CloseTab(new(Remote, Lab, Build)));

        Assert.AreEqual(Build, mux.Closes.Keys.Single());
        CollectionAssert.AreEqual(new[] { "close focus", "apply" }, ui.Events);
        Assert.AreEqual(Right, selection.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ARefusedCurrentCloseReportsTheFailureAndAllowsRetryOnTheSameTab(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.FocusPane(Right);
        var operations = new RecordingWindowUI().CreateOperations(selection);
        var target = new TabTarget(Remote, Lab, Build);

        Invoke(operations, mapped, static window => window.CloseCurrentTab());
        var first = mux.Closes[Build];
        Assert.IsFalse(operations.CanCloseTab(target));
        first.SetResult(new CloseResult.Failed("Refused."));

        Assert.AreEqual(new NoticeTransition.Show("Could not confirm closing this tab. Refused."), selection.Refresh().Notice);
        Assert.IsTrue(operations.CanCloseTab(target));
        Assert.AreEqual(Right, selection.Focus);
        Invoke(operations, mapped, static window => window.CloseTab(new(Remote, Lab, Build)));

        Assert.AreEqual(Build, mux.Closes.Keys.Single());
        Assert.AreNotSame(first, mux.Closes[Build]);
        Assert.IsFalse(operations.CanCloseTab(target));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RenderingShowsLiveCloseAffordancesWithoutReplayingCloseRequests(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        ui.Rendering = () =>
        {
            Assert.IsTrue(operations.CanCloseTab(new(Remote, Lab, Build)));
            Invoke(operations, mapped, static window => window.CloseTab(new(Remote, Lab, Build)));
        };
        operations.SelectSpace(new(Remote, Lab));
        Assert.IsEmpty(mux.Closes);

        ui.Rendering = () =>
        {
            ui.Rendering = null;
            Assert.IsFalse(operations.CanCloseTab(new(Remote, Lab, Build)));
            Assert.IsTrue(operations.CanCloseTab(new(Remote, Lab, Shell)));
            Invoke(operations, mapped, static window => window.CloseCurrentTab());
        };
        operations.CloseTab(new(Remote, Lab, Build));

        Assert.AreEqual(Build, mux.Closes.Keys.Single());
        CollectionAssert.AreEqual(new[] { "apply", "apply" }, ui.Events);
    }

    [TestMethod]
    public void ClosingInAnotherWindowUsesItsOwnSelectionAndFocusEvenDuringRender()
    {
        var mux = NavigationCatalog();
        using var first = OpenSelection(mux);
        using var second = OpenSelection(mux);
        second.FocusPane(Right);
        var (left, leftOperations) = CoveredWindow(first);
        var (right, rightOperations) = CoveredWindow(second);
        var closeRight = Map(rightOperations, static window => window.CloseCurrentTab());
        left.Rendering = () => Press(closeRight);

        leftOperations.CloseCurrentTab();

        CollectionAssert.AreEquivalent(new[] { Editor, Build }, mux.Closes.Keys.ToArray());
        CollectionAssert.AreEqual(new[] { "close focus", "apply" }, left.Events);
        CollectionAssert.AreEqual(left.Events, right.Events);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void CloseRechecksCapabilityAndWindowLifetimeAfterShowingTheGlyph(bool mapped, bool closing)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        var live = selection.Snapshot;
        Assert.IsTrue(operations.CanCloseTab(new(Home, Work, Editor)));
        mux.Publish(live.Next(new(true, true, false), live.Machines, live.Sessions.Values, [], []));
        selection.Refresh();
        CheckBlocked();

        mux.Publish(selection.Snapshot.Next(live.Capabilities, live.Machines, live.Sessions.Values, [], []));
        selection.Refresh();
        Assert.IsTrue(operations.CanCloseTab(new(Home, Work, Editor)));
        if (closing) ui.IsClosing = true;
        else
        {
            mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
            selection.Refresh();
            selection.Dispose();
        }
        CheckBlocked();

        void CheckBlocked()
        {
            Assert.IsFalse(operations.CanCloseTab(new(Home, Work, Editor)));
            Invoke(operations, mapped, static window => window.CloseTab(new(Home, Work, Editor)));
            Invoke(operations, mapped, static window => window.CloseCurrentTab());
            Assert.IsEmpty(mux.Closes);
            Assert.IsEmpty(ui.Events);
        }
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void LateCloseAcceptanceHandsOffOnlyWithoutInterveningNavigation(bool mapped, bool navigate)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.EnterSpace(Remote, Lab);
        var operations = new RecordingWindowUI().CreateOperations(selection);
        Invoke(operations, mapped, static window => window.CloseCurrentTab());

        RemoveShell(mux);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(selection.Refresh().TerminalView);
        if (navigate) operations.SelectSpace(new(Home, Work));
        mux.Closes[Shell].SetResult(new CloseResult.Accepted());

        var change = selection.Refresh().TerminalView;
        if (navigate)
        {
            Assert.IsInstanceOfType<TerminalViewTransition.Keep>(change);
            Assert.AreEqual(WorkSession, selection.Focus);
        }
        else
        {
            var neighbor = Assert.IsInstanceOfType<TerminalViewTransition.Select>(change);
            Assert.AreEqual(Left, neighbor.Pane);
            Assert.AreEqual(HandoffFocus.FromClose, neighbor.Focus);
        }
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ANewShellRequestPreventsALateCloseFromSelectingTheNeighbor(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.EnterSpace(Remote, Lab);
        var operations = new RecordingWindowUI().CreateOperations(selection);
        Invoke(operations, mapped, static window => window.CloseTab(new(Remote, Lab, Shell)));
        operations.CreateTab();
        RemoveShell(mux);
        mux.Closes[Shell].SetResult(new CloseResult.Accepted());

        Assert.IsInstanceOfType<TerminalViewTransition.Release>(selection.Refresh().TerminalView);
        Assert.IsNull(selection.Tab);
        Assert.IsTrue(selection.AwaitingCreatedSelection);
    }

    [TestMethod]
    public void FailedCloseRenderPreservesUnappliedNavigationWithoutResendingTheClose()
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        ui.Rendering = () => throw new InvalidOperationException("Render failed");
        Assert.ThrowsExactly<InvalidOperationException>(() => operations.SelectSpace(new(Remote, Lab)));
        Assert.ThrowsExactly<InvalidOperationException>(() => operations.CloseTab(new(Remote, Lab, Build)));

        ui.Rendering = null;
        operations.CloseTab(new(Remote, Lab, Build));
        Assert.IsEmpty(ui.Events);
        Assert.IsNotNull(ui.Card);
        Assert.AreEqual(Build, mux.Closes.Keys.Single());
        operations.SelectTab(new(Remote, Lab, Shell));
        Assert.AreEqual(Prompt, Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView).Pane);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
    }
}
