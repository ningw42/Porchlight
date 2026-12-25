using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowSelectionTests
{
    static readonly MachineSnapshot Amber = new(new("bronze"), "Amber", false, MachineState.NeedsAttention, "Paused", null, []);
    static readonly MachineSnapshot Indigo = new(new("plum"), "Indigo", false, MachineState.Unavailable, "Away", null, []);

    [TestMethod]
    public void RetryRefusalKeepsTheOtherRetryCreationCloseAndFocusedSplitPane()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Full, [Tiled, Amber, Indigo],
            [new(Left, Remote, ""), new(Right, Remote, ""), new(Prompt, Remote, "")], [], []);
        mux.Publish(live);
        window.Refresh();
        Selected(Right, window.FocusPane(Right));
        Kept(window.BeginReconnectMachine(Amber.Id));
        Kept(window.BeginCloseTab(Shell));
        Kept(window.BeginCreateTab(Work));
        Kept(window.BeginReconnectMachine(Indigo.Id));
        mux.Reconnects[Indigo.Id].SetResult(new ReconnectResult.Failed("Request refused."));
        Kept(window.Refresh(), new NoticeTransition.Show("Request refused.", NoticeScope.Sidebar));
        Assert.IsTrue(window.IsReconnectingMachine(Amber.Id));
        Assert.IsTrue(window.CanReconnectMachine(Indigo.Id));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Accepted());
        Kept(window.Refresh());
        Assert.IsTrue(window.IsClosingTab(Shell));
        Assert.IsTrue(window.AwaitingCreatedSelection);
        Assert.AreEqual(Remote, window.Machine);
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(Right, window.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void EveryRetryClearsOnEndOrDisposalWithoutWaitingForReplies(bool dispose)
    {
        using var window = OpenWindow();
        mux.Publish(Connecting.Next(default, [Amber, Indigo], [], [], []));
        window.Refresh();
        window.BeginReconnectMachine(Amber.Id);
        window.BeginReconnectMachine(Indigo.Id);
        if (dispose) window.Dispose();
        else
        {
            mux.Publish(MultiplexerSnapshot.Ended("Lost connection."));
            mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Disconnected());
            Cleared(window.Refresh(), new NoticeTransition.Show("Lost connection.", NoticeScope.Pane));
        }
        foreach (var id in new[] { Amber.Id, Indigo.Id })
        {
            Assert.IsFalse(window.IsReconnectingMachine(id));
            Assert.IsFalse(window.CanReconnectMachine(id));
            Kept(window.BeginReconnectMachine(id));
        }
        int before = wakes;
        mux.Reconnects[Indigo.Id].SetResult(new ReconnectResult.Failed("Too late."));
        if (dispose) Assert.AreEqual(before, wakes);
        Kept(window.Refresh());
    }

    [TestMethod]
    public void RetryOfSuspendedMachineRestoresOnlyFromTheCatalog()
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        var offline = Drop(live);
        mux.Publish(offline);
        Cleared(window.Refresh());
        Kept(window.BeginReconnectMachine(Remote));
        mux.Reconnects[Remote].SetResult(new ReconnectResult.Failed("Try again."));
        Kept(window.Refresh(), new NoticeTransition.Show("Try again."));
        Kept(window.BeginReconnectMachine(Remote), new NoticeTransition.Clear("Try again."));
        mux.Reconnects[Remote].SetResult(new ReconnectResult.Accepted());
        Kept(window.Refresh());
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Focus);
        mux.Publish(WithSplit(offline));
        Selected(Right, window.Refresh());
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(Editor, window.Tab);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RetryRefusalFoldsAfterItsRevisionWithoutRevokingAnExitHandoff(bool replyFirst)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Full, [RemoteMachine, Amber], [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        mux.Publish(live);
        var token = Selected(Left, window.Refresh()).Token;
        Cleared(window.AttachmentEnded(token, Exited, true), new NoticeTransition.Show("Program exited.", NoticeScope.Pane));
        Kept(window.BeginReconnectMachine(Amber.Id));
        void Refuse() => mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("No route."));
        if (replyFirst) Refuse();
        var remaining = RemoteMachine with { Spaces = [Project with { Tabs = [Run] }] };
        mux.Publish(live.Next(Full, [remaining, Amber], [new(Prompt, Remote, "")], [], []));
        if (!replyFirst) Refuse();
        // The handoff clears an earlier refusal but not one stamped at the new revision.
        Selected(Prompt, window.Refresh(), HandoffFocus.FromPane,
            notice: replyFirst ? new NoticeTransition.Clear() : new NoticeTransition.Show("No route."));
        Assert.AreEqual(Prompt, window.Focus);
    }

    [TestMethod]
    public void RetryRefusalIsIndependentOfStreamLossOnAnotherMachine()
    {
        using var window = OpenWindow();
        mux.Publish(Connecting.Next(default, [Local, Amber], [new(Map, Home, "")], [], []));
        var token = Selected(Map, window.Refresh()).Token;
        Kept(window.BeginReconnectMachine(Amber.Id));
        Cleared(window.AttachmentEnded(token, new(AttachmentEndKind.Disconnected, "Stream lost."), true),
            new NoticeTransition.Show("Stream lost.", NoticeScope.Pane));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("Refused."));
        Kept(window.Refresh(), new NoticeTransition.Show("Refused.", NoticeScope.Sidebar));
        Assert.IsTrue(window.CanReconnectMachine(Amber.Id));

        Kept(window.BeginReconnectMachine(Amber.Id), new NoticeTransition.Clear("Refused."));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("Try later."));
        Kept(window.Refresh(), new NoticeTransition.Show("Try later."));
    }

    [TestMethod]
    public void RetryRefusalSurvivesUnrelatedUpdatesWhileTheSelectedMachineIsOffline()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Full, [Amber, Indigo], [], [], []);
        mux.Publish(live);
        Cleared(window.Refresh());
        Kept(window.BeginReconnectMachine(Amber.Id));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("Not configured."));
        var updated = live.Next(Full, [Amber, Indigo with { DisplayName = "Elsewhere" }], [], [], []);
        mux.Publish(updated);
        Kept(window.Refresh(), new NoticeTransition.Show("Not configured."));
        mux.Publish(updated.Next(Full, [Amber], [], [], []));
        Kept(window.Refresh());
        Assert.IsTrue(window.CanReconnectMachine(Amber.Id));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RetryRefusalIsVisibleWhenTheSelectedAliasWasReassigned(bool replyFirst)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(default, [Amber], [], [], []);
        mux.Publish(live);
        window.Refresh();
        Kept(window.BeginReconnectMachine(Amber.Id));
        void Refuse() => mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("Machine changed."));
        if (replyFirst) Refuse();
        mux.Publish(live.Next(default, [Indigo with { DisplayName = Amber.DisplayName }], [], [], []));
        if (!replyFirst) Refuse();
        Cleared(window.Refresh(), new NoticeTransition.Show("Machine changed."));
        Assert.IsNull(window.Machine);
        Assert.IsFalse(window.IsReconnectingMachine(Amber.Id));
    }

    [TestMethod]
    public void RetryKeepsTheSettlingBackstageLaunchAndItsCoveredPane()
    {
        using var window = OpenWindow();
        var pending = Connecting.Next(default, [RemoteMachine, Local, Amber], BothMachines, [], [],
            launch: new(Remote, Child, Exact: true, Settling: true));
        mux.Publish(pending);
        Kept(window.Refresh());
        Kept(window.BeginReconnectMachine(Amber.Id));
        clock.Advance(TimeSpan.FromSeconds(4));
        Kept(window.Refresh());
        mux.Publish(pending.Next(default, pending.Machines, [.. BothMachines, new(Child, Remote, "")],
            [new(Child, Home, Other, Map)], [], launch: new(Remote, Child, Exact: true)));
        Selected(Map, window.Refresh(), card: Child);
        Kept(window.EnterBackstage());
        Assert.IsTrue(window.IsReconnectingMachine(Amber.Id));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Accepted());
        Kept(window.Refresh());
        Kept(window.BeginReconnectMachine(Amber.Id));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("No route."));
        Kept(window.Refresh(), new NoticeTransition.Show("No route."));
        Assert.AreEqual(Home, window.Machine);
        Assert.AreEqual(Other, window.Space);
        Assert.AreEqual(new TabId("chart"), window.Tab);
        Assert.AreEqual(Map, window.Focus);
        Assert.IsTrue(window.CanReconnectMachine(Amber.Id));
    }

    [TestMethod]
    public void SupersededRetryCannotPreserveCreationFeedbackWhenTheSelectedMachineIsRemoved()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Full, [Amber, Local], [new(Map, Home, "")], [], [], launch: new(Amber.Id));
        mux.Publish(live);
        Cleared(window.Refresh());
        Kept(window.BeginReconnectMachine(Amber.Id));
        Kept(window.BeginCreateSpace(Home));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("Retry refused."));
        mux.Launch.SetResult(new CreateResult.Failed("No space."));
        mux.Publish(live.Next(Full, [Local], [new(Map, Home, "")], [], []));
        Cleared(window.Refresh());
        Assert.IsNull(window.Machine);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RetryRefusalExpiresWhenTheTargetStartsDialingOrRecovers(bool recovered)
    {
        using var window = OpenWindow();
        var selected = Amber with { OfflineGuidance = "Check access." };
        var live = Connecting.Next(default, [selected, Indigo], [], [], []);
        mux.Publish(live);
        Cleared(window.Refresh());
        Assert.AreEqual("Check access.", window.OfflineGuidance);
        var target = recovered ? Indigo : selected;
        Kept(window.BeginReconnectMachine(target.Id));
        mux.Reconnects[target.Id].SetResult(new ReconnectResult.Failed("Already retrying."));
        Kept(window.Refresh(), new NoticeTransition.Show("Already retrying."));
        Assert.IsNull(window.OfflineGuidance);

        var changed = live.Next(default, recovered
            ? [selected, Indigo with { State = MachineState.Connected }]
            : [selected with { State = MachineState.Connecting }, Indigo], [], [], []);
        mux.Publish(changed);
        Kept(window.Refresh(), new NoticeTransition.Clear("Already retrying."));
        Assert.AreEqual("Check access.", window.OfflineGuidance);
        if (!recovered)
        {
            mux.Publish(changed.Next(default, [selected with { State = MachineState.Unavailable, OfflineGuidance = "Check network." }, Indigo], [], [], []));
            Kept(window.Refresh());
            Assert.AreEqual("Check network.", window.OfflineGuidance);
            Assert.IsTrue(window.CanReconnectMachine(Amber.Id));
        }
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RetryRefusalYieldsToNewGuidanceOnEitherMachineWithinTheSameFold(bool targetChanged)
    {
        using var window = OpenWindow();
        var selected = Amber with { OfflineGuidance = "Selected guidance." };
        var live = Connecting.Next(default, [selected, Indigo], [], [], []);
        mux.Publish(live);
        Cleared(window.Refresh());
        Kept(window.BeginReconnectMachine(Indigo.Id));
        mux.Reconnects[Indigo.Id].SetResult(new ReconnectResult.Failed("Not now."));
        var updated = live.Next(default, targetChanged
            ? [selected, Indigo with { OfflineGuidance = "Target guidance." }]
            : [selected with { OfflineGuidance = "New guidance." }, Indigo], [], [], []);
        mux.Publish(updated);
        Kept(window.Refresh(), new NoticeTransition.Clear("Not now."));
        Assert.AreEqual(targetChanged ? "Selected guidance." : "New guidance.", window.OfflineGuidance);
    }

    [TestMethod]
    public void RetryRefusalIsNotClearedByUnrelatedCreationFeedbackCleanup()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Full, [Local, Amber], [new(Map, Home, "")], [], []);
        mux.Publish(live);
        Selected(Map, window.Refresh());
        Kept(window.BeginCreateSpace(Home));
        clock.Advance(TimeSpan.FromSeconds(10));
        Kept(window.Refresh(), new NoticeTransition.Show(WindowSelection.CreationSlowNotice));
        Kept(window.BeginReconnectMachine(Amber.Id));
        mux.Reconnects[Amber.Id].SetResult(new ReconnectResult.Failed("No route."));
        Kept(window.Refresh(), new NoticeTransition.Show("No route."));
        Kept(window.EnterBackstage());
        Kept(window.BeginReconnectMachine(Amber.Id), new NoticeTransition.Clear("No route."));
    }

    [TestMethod]
    public void OnlyOfflineMachinesCanRetryAndAcceptanceWakesWithoutARevision()
    {
        using var window = OpenWindow();
        var id = Amber.Id;
        Assert.IsFalse(window.CanReconnectMachine(id));
        Kept(window.BeginReconnectMachine(id));
        var live = Connecting.Next(default, [Local, Amber, Indigo with { State = MachineState.Connecting }], [new(Map, Home, "")], [], []);
        mux.Publish(live);
        Selected(Map, window.Refresh());
        foreach (var target in new[] { Home, Indigo.Id, Remote })
        {
            Assert.IsFalse(window.CanReconnectMachine(target));
            Kept(window.BeginReconnectMachine(target));
        }
        Assert.IsEmpty(mux.Reconnects);
        Assert.IsTrue(window.CanReconnectMachine(id));
        Kept(window.BeginReconnectMachine(id));
        Assert.IsTrue(window.IsReconnectingMachine(id));
        Assert.IsFalse(window.CanReconnectMachine(id));
        Kept(window.BeginReconnectMachine(id));
        clock.Advance(TimeSpan.FromMinutes(1));
        Kept(window.Refresh());
        Assert.AreEqual(1, wakes);
        mux.Reconnects[id].SetResult(new ReconnectResult.Accepted());
        Assert.AreEqual(2, wakes);
        Assert.IsTrue(window.IsReconnectingMachine(id));
        Kept(window.Refresh());
        Assert.AreSame(live, window.Snapshot);
        Assert.IsFalse(window.IsReconnectingMachine(id));
        Assert.IsTrue(window.CanReconnectMachine(id));
        Assert.AreEqual(Map, window.Focus);
    }
}
