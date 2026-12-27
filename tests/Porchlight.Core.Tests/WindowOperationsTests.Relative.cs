using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    [TestMethod]
    public void RelativeTabsWrapOnTheStripInEachWindowsObservedOrder()
    {
        var mux = NavigationCatalog();
        var live = mux.CurrentSnapshot;
        var extraSession = new TerminalSessionId("rock");
        var extra = new TabSnapshot(new("ash"), Lab, "Notes", "Notes", new PaneNode(extraSession));
        var shell = live.FindTab(Shell)!;
        var build = live.FindTab(Build)!;
        var sessions = live.Sessions.Values.Append(new TerminalSessionSnapshot(extraSession, Remote, ""));
        Publish(shell, build, extra);
        using var first = OpenSelection(mux);
        using var second = OpenSelection(mux);
        var left = new RecordingWindowUI().CreateOperations(first);
        var right = new RecordingWindowUI().CreateOperations(second);
        left.SelectSpace(new(Remote, Lab));
        right.SelectSpace(new(Remote, Lab));
        right.SelectTab(new(Remote, Lab, Build));
        left.SelectNextTab();
        Assert.AreEqual(Build, first.Tab);

        Publish(shell, extra, build);
        first.Refresh();
        left.SelectNextTab();
        Assert.AreEqual(Shell, first.Tab);
        right.SelectNextTab();
        Assert.AreEqual(extra.Id, second.Tab);
        left.SelectPreviousTab();
        Assert.AreEqual(Build, first.Tab);
        left.SelectPreviousTab();
        Assert.AreEqual(extra.Id, first.Tab);

        void Publish(params TabSnapshot[] tabs)
        {
            var lab = live.FindSpace(Lab)! with { Tabs = [.. tabs] };
            mux.Publish(mux.CurrentSnapshot.Next(default, [Local, Empty with { Spaces = [lab] }], sessions, [], []));
        }
    }

    [TestMethod]
    public void RelativeSpacesFollowTheWholeSidebarEvenWhenHiddenAndCollapsed()
    {
        var mux = NavigationCatalog();
        var live = mux.CurrentSnapshot;
        var research = new SpaceSnapshot(new("ash"), Home, "Research", []);
        var home = Local with { Spaces = [.. Local.Spaces, research] };
        var idle = Empty with { Id = new("unused") };
        var remote = live.FindMachine(Remote)!;
        mux.Publish(live.Next(default, [home, idle, remote], live.Sessions.Values, [], []));
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI { Machines = { [Home] = true, [Remote] = false } };
        var operations = ui.CreateOperations(selection);
        operations.SelectSidebarMode(SidebarMode.Agents);
        operations.SetSidebarOpen(false);

        operations.SelectNextSpace();
        Assert.AreEqual(research.Id, selection.Space);
        Assert.IsNull(selection.Tab);
        operations.SelectNextSpace();
        Assert.AreEqual(Remote, selection.Machine);
        Assert.AreEqual(Lab, selection.Space);
        operations.SelectNextSpace();
        Assert.AreEqual(Work, selection.Space);
        operations.SelectPreviousSpace();
        Assert.AreEqual(Lab, selection.Space);
        Assert.IsFalse(ui.Machines[Remote]);
        Assert.IsFalse(ui.IsSidebarOpen);
        Assert.AreEqual(SidebarMode.Agents, ui.CurrentSidebarMode);

        home = Local with { Spaces = [research, .. Local.Spaces] };
        mux.Publish(selection.Snapshot.Next(default, [remote, idle, home], live.Sessions.Values, [], []));
        selection.Refresh();
        operations.SelectNextSpace();
        Assert.AreEqual(research.Id, selection.Space);
    }

    [TestMethod]
    public void RelativeNavigationStartsAtTheOwningMachineNotTheExecutionMachine()
    {
        using var selection = OpenSelection();
        var operations = new RecordingWindowUI().CreateOperations(selection);
        operations.SelectPane(Right); // Lab belongs to Remote, but this pane runs on Home.

        operations.SelectNextTab();
        Assert.AreEqual(Shell, selection.Tab);
        operations.SelectPreviousTab();
        Assert.AreEqual(Right, selection.Focus);
        operations.SelectNextSpace();
        Assert.AreEqual(Work, selection.Space);
    }

    [TestMethod]
    public void RelativeSingletonsLeaveTheLaunchAndCardAloneUntilExplicitReselection()
    {
        var mux = Catalog();
        var live = mux.CurrentSnapshot;
        mux.Publish(live.Next(new(true, true, true), live.Machines, live.Sessions.Values, [], []));
        using var selection = OpenSelection(mux);
        selection.BeginCreateTab(Work);
        var (ui, operations) = CoveredWindow(selection);

        AssertRelativeNavigationIsInert(selection, ui, operations);

        operations.SelectTab(new(Home, Work, Editor));
        Assert.IsFalse(selection.AwaitingCreatedSelection);
        CollectionAssert.AreEqual(new[] { "dismiss" }, ui.Events);
    }

    [TestMethod]
    public void RelativeNavigationCanEnterAnUnselectedSingleton()
    {
        using var selection = OpenSelection(Catalog(), browse: true);
        var operations = new RecordingWindowUI().CreateOperations(selection);

        operations.SelectPreviousTab();
        Assert.AreEqual(Editor, selection.Tab);
        operations.DeselectSpace(new(Home, Work));
        operations.SelectNextSpace();
        Assert.AreEqual(Work, selection.Space);
        Assert.AreEqual(WorkSession, selection.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void TabAndSpaceShortcutsEnterAnUnselectedScopeAtTheRequestedEnd(bool previous)
    {
        var mux = NavigationCatalog();
        var live = mux.CurrentSnapshot;
        mux.Publish(live.Next(default, live.Machines.Reverse(), live.Sessions.Values, [], [], launch: new(Remote)));
        using var selection = OpenSelection(mux, browse: true);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        Assert.AreEqual(Lab, selection.Space);
        Assert.IsNull(selection.Tab);

        var shortcuts = DefaultShortcuts(operations);
        var key = previous ? ShortcutKey.Left : ShortcutKey.Right;
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, key);
        Assert.AreEqual(previous ? Build : Shell, selection.Tab);
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, key);
        Assert.AreEqual(previous ? Shell : Build, selection.Tab);

        operations.DeselectSpace(new(Remote, Lab));
        ui.Events.Clear();
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.Right);
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.Left);
        Assert.IsEmpty(ui.Events);
        Assert.IsNull(selection.Space);

        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, previous ? ShortcutKey.Up : ShortcutKey.Down);
        Assert.AreEqual(previous ? Work : Lab, selection.Space);
    }

    [TestMethod]
    public void RelativeAndExactTabSelectionRestoreTheSameSplitPaneBeforeDismissal() =>
        AssertSplitPaneHandoff(Prompt, static window => window.SelectTab(new(Remote, Lab, Build)),
            static window => window.SelectNextTab());

    [TestMethod]
    public void RelativeAndExactSpaceSelectionRestoreTheSameSplitPaneBeforeDismissal() =>
        AssertSplitPaneHandoff(WorkSession, static window => window.SelectSpace(new(Remote, Lab)),
            static window => window.SelectPreviousSpace());

    static void AssertSplitPaneHandoff(TerminalSessionId from, Action<WindowOperations> selectExact,
        Action<WindowOperations> selectRelative)
    {
        var mux = NavigationCatalog();
        using var exact = OpenSelection(mux);
        using var relative = OpenSelection(mux);
        var (exactUI, exactOperations) = Prepare(exact);
        var (relativeUI, relativeOperations) = Prepare(relative);

        selectExact(exactOperations);
        Press(Map(relativeOperations, selectRelative));

        Assert.AreEqual(Remote, relative.Machine);
        Assert.AreEqual(Lab, relative.Space);
        Assert.AreEqual(Build, relative.Tab);
        Assert.AreEqual(Right, relative.Focus);
        Assert.IsFalse(relative.AwaitingCreatedSelection);
        Assert.IsTrue(relative.IsCreating);
        Assert.AreEqual(exactUI.Changes.Single(), relativeUI.Changes.Single());
        CollectionAssert.AreEqual(new[] { "apply", "dismiss", "focus leaf" }, relativeUI.Events);
        CollectionAssert.AreEqual(exactUI.Events, relativeUI.Events);

        (RecordingWindowUI, WindowOperations) Prepare(WindowSelection selection)
        {
            selection.FocusPane(Right);
            selection.FocusPane(from);
            selection.BeginCreateTab(selection.Space!.Value);
            var (ui, operations) = CoveredWindow(selection);
            ui.ReadyPane = Right;
            return (ui, operations);
        }
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RelativeNavigationWithNoDestinationsLeavesTheLaunchAndCardAlone(bool emptyStrip)
    {
        var machine = emptyStrip ? Empty with { Spaces = [new(Lab, Remote, "Lab", [])] } : Empty;
        var mux = new FakeMultiplexer(MultiplexerSnapshot.Connecting(0).Next(new(true, true, true), [machine], [], [], []));
        using var selection = OpenSelection(mux);
        selection.BeginCreateSpace(Remote);
        var (ui, operations) = CoveredWindow(selection);

        AssertRelativeNavigationIsInert(selection, ui, operations);
        Assert.AreEqual(emptyStrip ? Lab : null, selection.Space);
    }

    static void AssertRelativeNavigationIsInert(WindowSelection selection, RecordingWindowUI ui, WindowOperations operations)
    {
        operations.SelectNextTab();
        operations.SelectPreviousTab();
        operations.SelectNextSpace();
        operations.SelectPreviousSpace();

        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Assert.IsNotNull(ui.Card);
        Assert.IsEmpty(ui.Events);
    }
}
