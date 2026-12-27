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
        var extra = new TabSnapshot(new("ash"), Lab, "Notes", "Notes", new PaneNode(new("rock")));
        var shell = live.FindTab(Shell)!;
        var build = live.FindTab(Build)!;
        var sessions = live.Sessions.Values.Append(new TerminalSessionSnapshot(new("rock"), Remote, ""));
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
    public void RelativeSingletonsLeaveTheLaunchAndCardAloneUntilExplicitReselection()
    {
        var mux = Catalog();
        var live = mux.CurrentSnapshot;
        mux.Publish(live.Next(new(true, true, true), live.Machines, live.Sessions.Values, [], []));
        using var selection = OpenSelection(mux);
        selection.BeginCreateTab(Work);
        var (ui, operations) = CoveredWindow(selection);

        operations.SelectNextTab();
        operations.SelectPreviousTab();
        operations.SelectNextSpace();
        operations.SelectPreviousSpace();

        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Assert.IsNotNull(ui.Card);
        Assert.IsEmpty(ui.Events);
        operations.SelectTab(new(Home, Work, Editor));
        Assert.IsFalse(selection.AwaitingCreatedSelection);
        CollectionAssert.AreEqual(new[] { "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RelativeNavigationEntersAnUnselectedScopeAtTheRequestedEnd(bool previous)
    {
        var mux = NavigationCatalog();
        var live = mux.CurrentSnapshot;
        mux.Publish(live.Next(default, live.Machines.Reverse(), live.Sessions.Values, [], [], launch: new(Remote)));
        using var selection = OpenSelection(mux, browse: true);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        Assert.AreEqual(Lab, selection.Space);
        Assert.IsNull(selection.Tab);

        if (previous) operations.SelectPreviousTab();
        else operations.SelectNextTab();
        Assert.AreEqual(previous ? Build : Shell, selection.Tab);

        operations.DeselectSpace(new(Remote, Lab));
        ui.Events.Clear();
        operations.SelectNextTab();
        operations.SelectPreviousTab();
        Assert.IsEmpty(ui.Events);
        Assert.IsNull(selection.Space);

        if (previous) operations.SelectPreviousSpace();
        else operations.SelectNextSpace();
        Assert.AreEqual(previous ? Work : Lab, selection.Space);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RelativeAndExactNavigationRestoreTheSameSplitPaneBeforeDismissal(bool tab)
    {
        var mux = NavigationCatalog();
        using var exact = OpenSelection(mux);
        using var relative = OpenSelection(mux);
        var (directUI, direct) = Prepare(exact);
        var (keyUI, keys) = Prepare(relative);

        if (tab)
        {
            direct.SelectTab(new(Remote, Lab, Build));
            Press(Map(keys, static window => window.SelectNextTab()));
        }
        else
        {
            direct.SelectSpace(new(Remote, Lab));
            Press(Map(keys, static window => window.SelectPreviousSpace()));
        }

        Assert.AreEqual(Remote, relative.Machine);
        Assert.AreEqual(Lab, relative.Space);
        Assert.AreEqual(Build, relative.Tab);
        Assert.AreEqual(Right, relative.Focus);
        Assert.IsFalse(relative.AwaitingCreatedSelection);
        Assert.IsTrue(relative.IsCreating);
        Assert.AreEqual(directUI.Changes.Single(), keyUI.Changes.Single());
        CollectionAssert.AreEqual(new[] { "apply", "dismiss", "focus leaf" }, keyUI.Events);
        CollectionAssert.AreEqual(directUI.Events, keyUI.Events);

        (RecordingWindowUI, WindowOperations) Prepare(WindowSelection selection)
        {
            selection.FocusPane(Right);
            if (tab) selection.ChooseTab(Shell);
            else selection.EnterSpace(Home, Work);
            selection.BeginCreateTab(tab ? Lab : Work);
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

        operations.SelectNextTab();
        operations.SelectPreviousTab();
        operations.SelectNextSpace();
        operations.SelectPreviousSpace();

        Assert.AreEqual(emptyStrip ? Lab : null, selection.Space);
        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Assert.IsNotNull(ui.Card);
        Assert.IsEmpty(ui.Events);
    }
}
