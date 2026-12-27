using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    static readonly TerminalSessionId Helper = new("juniper"), Child = new("finch"), Orphan = new("copper");

    static FakeMultiplexer BackstageCatalog() => new(MultiplexerSnapshot.Connecting(0).Next(new(true, true, true),
        [Local, Empty], [new(WorkSession, Home, ""), new(Helper, Home, ""), new(Child, Remote, ""), new(Orphan, Remote, "")],
        [new(Helper, Home, Work, WorkSession), new(Child, Home, Work, WorkSession, Helper), new(Orphan, Remote)],
        [new(WorkSession, new("Pi"), AgentStatus.Working)]));

    static WindowOperations OpenChildCard(WindowSelection selection, RecordingWindowUI ui, bool fromAgent = false)
    {
        var operations = ui.CreateOperations(selection);
        if (fromAgent) operations.ShowAgentBackstage(WorkSession);
        else operations.ShowSpaceBackstage();
        operations.ChooseBackstage(Child);
        Assert.IsNull(ui.OpenPicker);
        Assert.AreEqual(Child, ui.CurrentCard?.Session.Id);
        return operations;
    }

    static (RecordingWindowUI, WindowOperations) OpenChildSwitcher(WindowSelection selection)
    {
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui);
        operations.ShowBackstageSwitcher();
        ui.Events.Clear();
        return (ui, operations);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSwitcherRendersOneRevisionButRechecksAtInvocation(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui);
        var live = selection.Snapshot;
        ui.Events.Clear();
        mux.Publish(live.Next(live.Capabilities, live.Machines, [live.Sessions[WorkSession]], [], live.Agents));

        Assert.IsTrue(operations.CanShowBackstageSwitcher); // The visible card and controls still describe the same revision.
        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Assert.IsEmpty(ui.Events);
        ui.Apply(selection.Refresh());
        Assert.IsFalse(operations.CanShowBackstageSwitcher);
        Assert.AreEqual(Child, ui.CurrentCard?.Session.Id);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSpaceDeckRejectsSurvivingChoicesWhenTheSelectedTabMovesBeforeRepaint(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        operations.ShowSpaceBackstage();
        var live = selection.Snapshot;
        var work = live.FindSpace(Work)! with { Tabs = [] };
        var destination = new SpaceId("pine:81");
        var tools = new SpaceSnapshot(destination, Home, "Tools", [live.FindTab(Editor)! with { SpaceId = destination }]);
        mux.Publish(live.Next(live.Capabilities, [Local with { Spaces = [work, tools] }, Empty], live.Sessions.Values,
            [new(Helper, Home, Work), new(Child, Home, tools.Id, WorkSession), new(Orphan, Remote)], live.Agents));
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        ui.OpenPicker = null;
        Invoke(operations, mapped, static window => window.ShowSpaceBackstage());
        CollectionAssert.AreEqual(new[] { "picker" }, ui.Events);
        ui.Apply(selection.Refresh());
        Assert.AreEqual(tools.Id, selection.Space);
        Invoke(operations, mapped, static window => window.ShowSpaceBackstage());
        Assert.AreEqual(new BackstageScope(Home, tools.Id), ui.OpenPicker?.Scope);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageNewSwitcherUsesSpaceIfTheAgentStoppedReportingBeforeRepaint(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui, fromAgent: true);
        var live = selection.Snapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, live.Sessions.Values, live.Backstage, []));
        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Assert.AreEqual(new BackstageScope(Home, Work), ui.OpenPicker?.Scope);
        Assert.AreEqual(Child, ui.OpenPicker?.SwitchFrom);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSwitcherFollowsALostSpaceWithoutReopeningTheCard(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui);
        var original = ui.Card;
        var live = selection.Snapshot;
        ui.Events.Clear();
        mux.Publish(live.Next(live.Capabilities, [Local with { Spaces = [] }, Empty],
            live.Sessions.Values.Where(s => s.Id != WorkSession),
            [new(Helper, Home), new(Child, Home, ParentSessionId: Helper), new(Orphan, Remote)], []));

        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Assert.AreEqual(new BackstageScope(Home), ui.OpenPicker?.Scope);
        Assert.AreSame(original, ui.Card);
        CollectionAssert.AreEqual(new[] { "apply", "picker" }, ui.Events);
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Assert.AreEqual(Helper, ui.CurrentCard?.Session.Id);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true), DataRow(true, true)]
    public void BackstageRetainedCardNeverFollowsItsOriginToAnotherMachine(bool mapped, bool moveSpace)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui, fromAgent: true);
        var live = selection.Snapshot;
        var work = live.FindSpace(Work)!;
        var destination = moveSpace ? Work : Lab;
        var moved = new SpaceSnapshot(destination, Remote, "Lab", [live.FindTab(Editor)! with { SpaceId = destination }]);
        var home = Local with { Spaces = moveSpace ? [] : [work with { Tabs = [] }] };
        mux.Publish(live.Next(live.Capabilities, [home, Empty with { Spaces = [moved] }],
            live.Sessions.Values.Where(s => s.Id != Child),
            [new(Helper, Home, moveSpace ? null : Work), new(Orphan, Remote, destination, WorkSession)], live.Agents));
        ui.Apply(selection.Refresh());

        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Assert.AreEqual(new BackstageScope(Home, moveSpace ? null : Work), ui.OpenPicker?.Scope);
        Invoke(operations, mapped, static window => window.ChooseBackstage(Orphan));
        Assert.AreEqual(Child, ui.CurrentCard?.Session.Id);
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Assert.AreEqual(Helper, ui.CurrentCard?.Session.Id);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true), DataRow(true, true)]
    public void BackstageRejectsSwitchesAndAncestorsFromPlacedOrDisownedCards(bool mapped, bool disowned)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = OpenChildSwitcher(selection);
        var live = selection.Snapshot;
        var work = live.FindSpace(Work)!;
        var placed = work with { Tabs = [.. work.Tabs, new(Build, Work, "Review", "Review", new PaneNode(Child))] };
        mux.Publish(live.Next(live.Capabilities, [Local with { Spaces = [disowned ? work : placed] }, Empty],
            live.Sessions.Values.Where(s => !disowned || s.Id != Child), live.Backstage.Where(b => b.SessionId != Child),
            live.Agents, disownedSessions: disowned ? [Child] : []));

        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Invoke(operations, mapped, static window => window.OpenBackstageAncestor(Helper));
        Assert.IsEmpty(ui.Events);
        ui.Apply(selection.Refresh());
        Assert.IsFalse(operations.CanShowBackstageSwitcher);
        Invoke(operations, mapped, static window => window.OpenBackstageAncestor(Helper));
        Assert.AreEqual(Child, ui.CurrentCard?.Session.Id);
        CollectionAssert.AreEqual(new[] { "apply" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSpaceDeckCannotCrossACoalescedMachineReplacement(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        operations.ShowSpaceBackstage();
        var live = selection.Snapshot;
        var removed = live.Next(live.Capabilities, [], [], [], []);
        mux.Publish(removed);
        mux.Publish(removed.Next(live.Capabilities, live.Machines, live.Sessions.Values, live.Backstage, live.Agents));

        Invoke(operations, mapped, static window => window.ChooseBackstage(Child));
        ui.OpenPicker = null;
        Invoke(operations, mapped, static window => window.ShowSpaceBackstage());
        CollectionAssert.AreEqual(new[] { "picker" }, ui.Events);
        ui.Apply(selection.Refresh());
        Assert.IsNull(selection.Space);
        operations.SelectSpace(new(Home, Work));
        Invoke(operations, mapped, static window => window.ShowSpaceBackstage());
        Assert.AreEqual(new BackstageScope(Home, Work), ui.OpenPicker?.Scope);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageAcceptedChoicesAndAncestorsCloseOnlyTheInvokingPicker(bool mapped)
    {
        using var selection = OpenSelection(BackstageCatalog());
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        operations.ShowSpaceBackstage();
        var picker = ui.OpenPicker;
        Assert.IsNotNull(picker);
        Invoke(operations, mapped, static window => window.ChooseBackstage(Orphan));
        Assert.AreSame(picker, ui.OpenPicker);
        Invoke(operations, mapped, static window => window.ChooseBackstage(Child));
        Assert.IsNull(ui.OpenPicker);
        Assert.AreEqual(Child, ui.CurrentCard?.Session.Id);

        operations.ShowBackstageSwitcher();
        Assert.IsNotNull(ui.OpenPicker);
        Invoke(operations, mapped, static window => window.OpenBackstageAncestor(Helper));
        Assert.IsNull(ui.OpenPicker);
        Assert.AreEqual(Helper, ui.CurrentCard?.Session.Id);
        CollectionAssert.AreEqual(new[] { "picker", "apply", "cover finch", "picker", "apply", "cover juniper" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageDismissalClosesTheSwitcherButLeavesIndependentDecksAlone(bool mapped)
    {
        using var selection = OpenSelection(BackstageCatalog());
        var (ui, operations) = OpenChildSwitcher(selection);
        Assert.IsNotNull(ui.OpenPicker);
        Invoke(operations, mapped, static window => window.DismissBackstageCard());
        Assert.IsNull(ui.OpenPicker);
        Assert.IsNull(ui.Card);

        operations.ShowSpaceBackstage();
        operations.ChooseBackstage(Child);
        operations.ShowMachineBackstage(Remote);
        var deck = ui.OpenPicker;
        Assert.IsNotNull(deck);
        Invoke(operations, mapped, static window => window.DismissBackstageCard());
        Assert.AreSame(deck, ui.OpenPicker);
        Assert.IsNull(ui.Card);
    }

    [TestMethod, DataRow(false, true), DataRow(true, true), DataRow(false, false), DataRow(true, false)]
    public void BackstageReselectionClosesTheSwitcherAndChecksActivityAtHandoff(bool mapped, bool activeAtHandoff)
    {
        using var selection = OpenSelection(BackstageCatalog());
        var (ui, operations) = OpenChildSwitcher(selection);
        ui.ReadyPane = WorkSession;
        ui.IsActive = !activeAtHandoff;
        Invoke(operations, mapped, static window => window.SelectSpace(new(Home, Work)));
        Assert.IsNotNull(ui.OpenPicker);
        ui.IsActive = activeAtHandoff;
        ui.Deferred!();
        Assert.IsNull(ui.OpenPicker);
        Assert.IsNull(ui.Card);
        CollectionAssert.AreEqual(activeAtHandoff ? new[] { "defer", "dismiss", "focus river" } : new[] { "defer", "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSwitcherKeepsItsOwnChoicesWhenTheAgentDeckDisappears(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux, browse: true);
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui, fromAgent: true);
        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        var live = selection.Snapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, live.Sessions.Values, live.Backstage, []));
        ui.Apply(selection.Refresh());
        // A returning agent does not promote a card that already stepped down to Space.
        mux.Publish(selection.Snapshot.Next(live.Capabilities, live.Machines, live.Sessions.Values, live.Backstage, live.Agents));
        ui.Apply(selection.Refresh());
        ui.Events.Clear();
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Assert.AreEqual(new BackstageScope(Home, Work), ui.CurrentCard?.Scope);
        Assert.IsNull(selection.Focus);
        CollectionAssert.AreEqual(new[] { "apply", "cover juniper" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSwitchDoesNotReplayOrReplaceACardAfterAFailedRenderOrDisconnect(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = OpenChildSwitcher(selection);
        var original = ui.Card;
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            operations.DismissBackstageCard();
            operations.OpenBackstageAncestor(Helper);
            throw new InvalidOperationException("Render failed");
        };
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            Invoke(operations, mapped, static window => window.ChooseBackstage(Helper)));
        Assert.AreSame(original, ui.Card);
        Assert.IsEmpty(ui.Events);
        ui.Rendering = () => mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Assert.AreSame(original, ui.Card);
        Invoke(operations, mapped, static window => window.OpenBackstageAncestor(Helper));
        ui.IsClosing = true;
        Invoke(operations, mapped, static window => window.DismissBackstageCard());
        CollectionAssert.AreEqual(new[] { "apply" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageRejectsAnOldSwitcherWhenItsCardMovesButTheChoiceSurvives(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = OpenChildSwitcher(selection);
        var original = ui.Card;
        var live = selection.Snapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, live.Sessions.Values,
            [new(Helper, Home, Work, WorkSession), new(Child, Home), new(Orphan, Remote)], live.Agents));
        Invoke(operations, mapped, static window => window.ChooseBackstage(Child));
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Assert.IsEmpty(ui.Events);
        ui.Apply(selection.Refresh());
        ui.Events.Clear();
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Assert.IsEmpty(ui.Events);
        Assert.AreSame(original, ui.Card);
    }

    [TestMethod, DataRow(false, true), DataRow(true, true), DataRow(false, false), DataRow(true, false)]
    public void BackstageExplicitDismissalHandsOffAnExitedCardOnlyInTheActiveWindow(bool mapped, bool active)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI { ReadyPane = WorkSession, IsActive = active };
        var operations = OpenChildCard(selection, ui);
        var live = selection.Snapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, [live.Sessions[WorkSession]], [], live.Agents));
        ui.Apply(selection.Refresh());
        ui.CurrentCard = ui.CurrentCard! with { Exited = true };
        Assert.IsFalse(operations.CanShowBackstageSwitcher);
        ui.Events.Clear();
        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Invoke(operations, mapped, static window => window.DismissBackstageCard());
        Invoke(operations, mapped, static window => window.DismissBackstageCard());
        Assert.IsNull(ui.Card);
        CollectionAssert.AreEqual(active ? new[] { "dismiss", "focus river" } : new[] { "dismiss" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageAncestorRequiresTheDisplayedLineageAndALiveExactTarget(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui, fromAgent: true);
        ui.Events.Clear();
        Invoke(operations, mapped, static window => window.OpenBackstageAncestor(Orphan));
        var live = selection.Snapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, live.Sessions.Values,
            [new(Helper, Home, Work, WorkSession), new(Child, Home, Work, WorkSession), new(Orphan, Remote)], live.Agents));
        Invoke(operations, mapped, static window => window.OpenBackstageAncestor(Helper));
        Assert.IsEmpty(ui.Events); // The old link is still painted, but Helper is now a sibling.
        mux.Publish(mux.CurrentSnapshot.Next(live.Capabilities, live.Machines,
            live.Sessions.Values.Where(s => s.Id != Child), live.Backstage.Where(b => b.SessionId != Child), live.Agents));
        ui.Apply(selection.Refresh()); // The departed card retains its last header through trailing output.
        ui.Events.Clear();
        Invoke(operations, mapped, static window => window.OpenBackstageAncestor(Helper));
        Assert.AreEqual(WorkSession, ui.CurrentCard?.Scope.AgentTarget);
        Assert.AreEqual(WorkSession, selection.Focus);
        CollectionAssert.AreEqual(new[] { "apply", "cover juniper" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSwitcherStepsDownFromAgentToSpaceToMachineInPlace(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = OpenChildCard(selection, ui, fromAgent: true);
        var original = ui.Card;
        AssertScope(new(Home, Work, WorkSession));

        var live = selection.Snapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, live.Sessions.Values, live.Backstage, []));
        ui.Apply(selection.Refresh());
        AssertScope(new(Home, Work));
        mux.Publish(selection.Snapshot.Next(live.Capabilities, [Local with { Spaces = [] }, Empty],
            live.Sessions.Values.Where(s => s.Id != WorkSession),
            [new(Helper, Home), new(Child, Home, ParentSessionId: Helper), new(Orphan, Remote)], []));
        ui.Apply(selection.Refresh());
        AssertScope(new(Home));
        Assert.AreSame(original, ui.Card);
        Assert.AreEqual(Remote, ui.CurrentCard?.Session.ExecutionMachineId);

        void AssertScope(BackstageScope expected)
        {
            Assert.IsTrue(operations.CanShowBackstageSwitcher);
            Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
            Assert.AreEqual(expected, ui.OpenPicker?.Scope);
            ui.OpenPicker = null;
        }
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageSwitcherReusesALiveViewButReplacesAnExitedOneWithoutUncoveringThePane(bool mapped)
    {
        using var selection = OpenSelection(BackstageCatalog());
        var ui = new RecordingWindowUI { ReadyPane = WorkSession };
        var operations = OpenChildCard(selection, ui);
        var original = ui.Card;
        ui.Events.Clear();

        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Assert.AreEqual(Child, ui.OpenPicker?.SwitchFrom);
        Assert.AreEqual(new BackstageScope(Home, Work), ui.OpenPicker?.Scope);
        ui.OpenPicker = null; // Escape is local to the flyout.
        Invoke(operations, mapped, static window => window.ChooseBackstage(Helper));
        Assert.AreSame(original, ui.Card);
        operations.SelectSpace(new(Home, Work));
        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Invoke(operations, mapped, static window => window.ChooseBackstage(Child));
        Assert.IsNull(ui.OpenPicker);
        ui.Deferred!();
        Assert.AreSame(original, ui.Card);
        ui.CurrentCard = ui.CurrentCard! with { Exited = true };
        Invoke(operations, mapped, static window => window.ShowBackstageSwitcher());
        Invoke(operations, mapped, static window => window.ChooseBackstage(Child));
        Assert.AreNotSame(original, ui.Card);
        CollectionAssert.AreEqual(new[] { "picker", "defer", "picker", "apply", "refocus finch", "picker", "apply", "cover finch" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageChoiceAppliesOnceBeforeCoveringAndDisarmsOnlyTheLaunchHandoff(bool mapped)
    {
        var mux = BackstageCatalog();
        var clock = new FakeTimeProvider();
        using var selection = OpenSelection(mux, clock);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        operations.CreateTab();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.IsInstanceOfType<NoticeTransition.Show>(selection.Refresh().Notice);
        ui.Events.Clear();
        ui.Changes.Clear();

        Invoke(operations, mapped, static window => window.ShowAgentBackstage(WorkSession));
        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Invoke(operations, mapped, static window => window.ChooseBackstage(Orphan));
        Assert.IsTrue(selection.AwaitingCreatedSelection);
        Assert.IsNull(ui.Card);
        Invoke(operations, mapped, static window => window.ChooseBackstage(Child));

        CollectionAssert.AreEqual(new[] { "picker", "apply", "cover finch" }, ui.Events);
        Assert.AreEqual(new NoticeTransition.Clear(WindowSelection.CreationSlowNotice), ui.Changes.Single().Notice);
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsFalse(selection.AwaitingCreatedSelection);
        Assert.IsTrue(selection.IsCreating);
        Assert.AreEqual(Remote, ui.CurrentCard?.Session.ExecutionMachineId);
        Assert.AreEqual(WorkSession, ui.CurrentCard?.Scope.AgentTarget);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageRejectsALostAgentBeforeRepaintAndCancelsStartupOnlyForAnOpenedPicker(bool mapped)
    {
        var mux = BackstageCatalog();
        var live = mux.CurrentSnapshot;
        mux.Publish(live.Next(live.Capabilities, live.Machines, live.Sessions.Values, live.Backstage, live.Agents,
            launch: new(Home, Settling: true)));
        using var inspecting = OpenSelection(mux);
        using var idle = OpenSelection(mux);
        var first = new RecordingWindowUI();
        var second = new RecordingWindowUI();
        var operations = first.CreateOperations(inspecting);
        var other = second.CreateOperations(idle);
        Assert.IsNull(inspecting.Space);
        mux.Publish(inspecting.Snapshot.Next(live.Capabilities, live.Machines, live.Sessions.Values, live.Backstage, []));
        Invoke(other, mapped, static window => window.ShowAgentBackstage(WorkSession));
        Assert.IsEmpty(second.Events);
        first.Rendering = () => operations.ShowAgentBackstage(WorkSession);
        Invoke(operations, mapped, static window => window.ShowMachineBackstage(Remote));
        inspecting.Refresh();
        idle.Refresh();
        Assert.IsNull(inspecting.Space);
        Assert.AreEqual(Work, idle.Space);
        Invoke(other, mapped, static window => window.ShowAgentBackstage(WorkSession));
        second.IsClosing = true;
        Invoke(other, mapped, static window => window.ShowSpaceBackstage());
        Assert.IsEmpty(second.Events);
        CollectionAssert.AreEqual(new[] { "picker" }, first.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void BackstageDecksInspectOnlyTheirOwnScopeWithoutEnteringACard(bool mapped)
    {
        var mux = BackstageCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI { SettingsReady = false };
        var operations = ui.CreateOperations(selection);

        Invoke(operations, mapped, static window => window.ShowMachineBackstage(Home));
        Assert.IsNull(ui.OpenPicker); // The space children do not belong to the machine deck.
        Invoke(operations, mapped, static window => window.ShowMachineBackstage(Remote));
        Assert.AreEqual(new BackstageScope(Remote), ui.OpenPicker?.Scope);
        Invoke(operations, mapped, static window => window.ShowSpaceBackstage());
        Assert.AreEqual(new BackstageScope(Remote), ui.OpenPicker?.Scope);
        ui.OpenPicker = null;
        Invoke(operations, mapped, static window => window.ShowSpaceBackstage());
        Assert.AreEqual(new BackstageScope(Home, Work), ui.OpenPicker?.Scope);
        ui.OpenPicker = null;
        Invoke(operations, mapped, static window => window.ShowAgentBackstage(WorkSession));
        Assert.AreEqual(new BackstageScope(Home, AgentTarget: WorkSession), ui.OpenPicker?.Scope);
        CollectionAssert.AreEqual(new[] { "picker", "picker", "picker" }, ui.Events);
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsEmpty(mux.Requests);
    }
}
