using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowSelectionTests
{
    static readonly MultiplexerCapabilities Full = new(true, true, true);
    static readonly TabSnapshot Third = new(NewTab, Work, "Private title", "Third", new PaneNode(First));
    static readonly SpaceSnapshot Strip = Project with { Tabs = [Edit, Run, Third] };

    void Publish(params SpaceSnapshot[] spaces)
    {
        var sessions = spaces.SelectMany(s => s.Tabs).SelectMany(t => t.Layout.Panes())
            .Select(id => new TerminalSessionSnapshot(id, Remote, "Private title", DisplayLocator: $"remote/{id.Value}"));
        mux.Publish(mux.CurrentSnapshot.Next(Full, [RemoteMachine with { Spaces = [.. spaces] }], sessions, [], []));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void AcceptanceAndRemovalInEitherOrderUseTheLastSlotEvenAfterARefusedRetry(bool acceptedFirst)
    {
        using var window = OpenWindow();
        Publish(Strip);
        window.Refresh();
        window.ChooseTab(NewTab);
        Kept(window.BeginCloseTab(NewTab));
        if (acceptedFirst)
        {
            mux.Closes[NewTab].SetResult(new CloseResult.Accepted());
            Kept(window.Refresh());
            window.BeginCloseTab(NewTab);
            mux.Closes[NewTab].SetResult(new CloseResult.Failed("Refused."));
            Kept(window.Refresh(), new NoticeTransition.Show("Could not confirm closing remote/stone. Refused."));
        }
        Publish(Project);
        if (!acceptedFirst)
        {
            Kept(window.Refresh());
            Assert.IsNull(window.Tab);
            mux.Closes[NewTab].SetResult(new CloseResult.Accepted());
        }
        Selected(Prompt, window.Refresh(), HandoffFocus.FromClose);
        Assert.AreEqual(Shell, window.Tab);
    }

    static readonly AttachmentEnd Exited = new(AttachmentEndKind.Exited, "Program exited.");
    static readonly AttachmentEnd Detached = new(AttachmentEndKind.Detached, null);

    [TestMethod, DataRow(true, true), DataRow(false, true), DataRow(true, false), DataRow(false, false)]
    public void ExitAndRemovalInEitherOrderPreserveTheVacatedSlotAndPaneFocus(bool streamFirst, bool focused)
    {
        using var window = OpenWindow();
        Publish(Strip);
        window.Refresh();
        var token = Selected(Prompt, window.ChooseTab(Shell)).Token;
        var remaining = Strip with { Tabs = [Edit, Third] };
        if (streamFirst)
        {
            Cleared(window.AttachmentEnded(token, Exited, focused), new NoticeTransition.Show("Program exited.", NoticeScope.Pane));
            Assert.IsNull(window.Tab);
            Publish(remaining);
        }
        else
        {
            Publish(remaining);
            Kept(window.Refresh());
            Assert.IsNull(window.Tab);
        }
        var next = Selected(First, streamFirst ? window.Refresh() : window.AttachmentEnded(token, Exited, focused),
            focused ? HandoffFocus.FromPane : HandoffFocus.None);
        Assert.AreNotEqual(token, next.Token);
        Kept(window.AttachmentEnded(token, Exited, true));
        Kept(window.TerminalViewHostingFailed(token, "Stale."));
        Assert.AreEqual(First, window.Focus);
        Cleared(window.TerminalViewHostingFailed(next.Token, "Could not host."), new NoticeTransition.Show("Could not host."));
        Assert.IsNull(window.Tab);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void SlowCloseUsesOnlyTheCurrentSinglePaneLocatorAndClearsOnTheLateReply(bool split)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [split ? Split : Edit, Run] });
        var live = window.Refresh().Snapshot;
        window.BeginCloseTab(Editor);
        clock.Advance(TimeSpan.FromMilliseconds(9999));
        Kept(window.Refresh());
        mux.Publish(live.Next(Full, live.Machines, live.Sessions.Values.Select(s => s with { DisplayLocator = "lab/river" }), [], []));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        string label = split ? "this tab" : "lab/river";
        string waiting = $"Still waiting to close {label}. Check the machine before trying again.";
        Kept(window.Refresh(), new NoticeTransition.Show(waiting));
        Assert.IsTrue(window.IsClosingTab(Editor));
        Assert.IsFalse(window.CanCloseTab(Editor));
        Kept(window.Refresh());
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        Kept(window.Refresh(), new NoticeTransition.Clear(waiting));
        Assert.IsTrue(window.CanCloseTab(Editor));
        Assert.AreEqual(Left, window.Focus);
    }

    static readonly TabSnapshot NestedSplit = Split with {
        Layout = new SplitNode(SplitDirection.Horizontal, .5, new PaneNode(Left),
            new SplitNode(SplitDirection.Vertical, .5, new PaneNode(First), new PaneNode(Right)))
    };

    [TestMethod, DataRow(true), DataRow(false)]
    public void ClosingASplitHoldsOffTheNearestSiblingUntilRefusalOrHandsOffTheWholeTab(bool refused)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [NestedSplit, Run] });
        window.Refresh();
        window.FocusPane(First);
        window.BeginCloseTab(Editor);
        Publish(Project with { Tabs = [Split, Run] });
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        Assert.IsNull(window.Focus);
        mux.Closes[Editor].SetResult(refused ? new CloseResult.Failed("Refused.") : new CloseResult.Accepted());
        if (refused)
            Selected(Right, window.Refresh(), HandoffFocus.FromPane,
                notice: new NoticeTransition.Show("Could not confirm closing this tab. Refused."));
        else
        {
            Kept(window.Refresh());
            Publish(Project with { Tabs = [Run] });
            Selected(Prompt, window.Refresh(), HandoffFocus.FromClose);
        }
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void SplitUsesTheNearestSurvivingBranchNotTheFirstLeaf(bool focused)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [NestedSplit, Run] });
        window.Refresh();
        var token = Selected(First, window.FocusPane(First)).Token;
        window.AttachmentEnded(token, Exited, focused);
        Publish(Project with { Tabs = [Split, Run] });
        Selected(Right, window.Refresh(), focused ? HandoffFocus.FromPane : HandoffFocus.None);
    }

    [TestMethod, DataRow("backstage"), DataRow("disowned"), DataRow("replaced")]
    public void UnplacingAnyLiveLeafRevokesEvenAnAcceptedCloseAndRetainsTheRetiringNotice(string destination)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Split, Run] });
        var token = Selected(Left, window.Refresh()).Token;
        window.BeginCloseTab(Editor);
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        var remaining = Project with { Tabs = [Run] };
        if (destination == "replaced") Publish(Project with { Tabs = [Third with { Layout = new PaneNode(Right) }, Run] });
        else
        {
            bool backstage = destination == "backstage";
            mux.Publish(mux.CurrentSnapshot.Next(Full, [RemoteMachine with { Spaces = [remaining] }],
                backstage ? [new(Prompt, Remote, ""), new(Right, Remote, "")] : [new(Prompt, Remote, "")],
                backstage ? [new(Right, Remote)] : [], [], disownedSessions: backstage ? [] : [Right]));
        }
        Publish(remaining); // Overtake the only revision that explains the loss.
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        Assert.IsNull(window.Tab);
        Cleared(window.AttachmentEnded(token, new(AttachmentEndKind.Unavailable, "Detached."), true),
            new NoticeTransition.Show("Detached.", NoticeScope.Pane));
        Kept(window.Refresh());
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RefusalDoesNotExitOrLoseAnAlreadyCapturedSlot(bool removedFirst)
    {
        using var window = OpenWindow();
        Publish(Strip);
        window.Refresh();
        var token = Selected(Prompt, window.ChooseTab(Shell)).Token;
        window.BeginCloseTab(Shell);
        var remaining = Strip with { Tabs = [Edit, Third] };
        if (removedFirst) Publish(remaining);
        mux.Closes[Shell].SetResult(new CloseResult.Failed("No."));
        if (removedFirst) Kept(window.Refresh());
        else
        {
            Kept(window.Refresh(), new NoticeTransition.Show("Could not confirm closing remote/wind. No."));
            Publish(remaining);
            Kept(window.Refresh());
        }
        Selected(First, window.AttachmentEnded(token, Exited, false), HandoffFocus.None);
    }

    [TestMethod, DataRow(AttachmentEndKind.Disconnected), DataRow(AttachmentEndKind.Unavailable)]
    public void OnlyPriorAcceptanceOutlivesStreamLossAndLateRefusalCannotReplaceIt(AttachmentEndKind kind)
    {
        foreach (var outcome in new[] { "early", "late", "refused" })
        {
            Publish(Project);
            using var window = OpenWindow();
            var token = Selected(Left, window.Refresh()).Token;
            window.BeginCloseTab(Editor);
            if (outcome == "early") mux.Closes[Editor].SetResult(new CloseResult.Accepted());
            Cleared(window.AttachmentEnded(token, new(kind, "Stream lost."), true),
                new NoticeTransition.Show("Stream lost.", NoticeScope.Pane));
            if (outcome != "early")
                mux.Closes[Editor].SetResult(outcome == "late" ? new CloseResult.Accepted() : new CloseResult.Failed("No."));
            Kept(window.Refresh());
            Publish(Project with { Tabs = [Run] });
            if (outcome == "early") Selected(Prompt, window.Refresh(), HandoffFocus.FromClose);
            else Kept(window.Refresh());
        }
    }

    [TestMethod]
    public void BackgroundClosesAreIndependentAcrossStripDisplacementAndUnrelatedFeedbackSurvivesRefocus()
    {
        using var window = OpenWindow();
        mux.Publish(WritableSnapshot());
        window.Refresh();
        Assert.IsFalse(window.CanCloseTab(Editor));
        Kept(window.BeginCloseTab(Editor));
        Assert.IsEmpty(mux.Closes);
        Publish(Strip, Below);
        window.Refresh();
        window.EnterSpace(Remote, Work);
        Kept(window.BeginCloseTab(Shell));
        Kept(window.BeginCloseTab(Shell));
        Kept(window.BeginCloseTab(NewTab));
        Assert.HasCount(2, mux.Closes);
        Assert.AreEqual(Left, window.Focus);
        window.EnterSpace(Remote, Other);
        mux.Closes[NewTab].SetResult(new CloseResult.Failed("Not visible."));
        Kept(window.Refresh());
        window.EnterSpace(Remote, Work);
        Assert.IsFalse(window.CanCloseTab(Shell));
        Assert.IsTrue(window.CanCloseTab(NewTab));
        mux.Closes[Shell].SetResult(new CloseResult.Failed("Busy."));
        Kept(window.Refresh(), new NoticeTransition.Show("Could not confirm closing remote/wind. Busy."));
        Assert.IsTrue(window.CanCloseTab(Shell));
        window.BeginCloseTab(Editor);
        Kept(window.FocusPane(Left));
        Kept(window.ChooseTab(Editor));
        Kept(window.EnterBackstage());
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        Publish(Project with { Tabs = [Run] });
        Selected(Prompt, window.Refresh(), HandoffFocus.FromClose);
    }

    static readonly SpaceSnapshot Alone = Project with { Tabs = [Edit] };
    static readonly SpaceSnapshot Empty = Project with { Tabs = [] };
    static readonly SpaceSnapshot Checking = Empty with { Settling = true };
    static readonly SpaceSnapshot Below = new(Other, Remote, "Other", [new(new("map"), Other, "Map", "Map", new PaneNode(Map))]);
    static readonly SpaceSnapshot Above = new(NewSpace, Remote, "Above", [Third with { SpaceId = NewSpace }]);
    static readonly SpaceSnapshot Recovering = new(new("empty"), Remote, "Recovering", [], Settling: true);

    [TestMethod, DataRow(true), DataRow(false)]
    public void PruningUsesTheLastSpaceOrderEvenAcrossAnUnseenInsertionAndSkipsEmptyRows(bool accepted)
    {
        using var window = OpenWindow();
        Publish(Above, Alone);
        window.Refresh();
        var token = Selected(Left, window.EnterSpace(Remote, Work)).Token;
        if (accepted)
        {
            window.BeginCloseTab(Editor);
            mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        }
        else window.AttachmentEnded(token, Exited, true);
        Publish(Above, Checking);
        var checking = window.Refresh();
        if (accepted) Assert.IsInstanceOfType<TerminalViewTransition.Release>(checking.TerminalView);
        Assert.AreEqual(Work, window.Space);
        Assert.IsNull(window.Focus);
        Publish(Above, Empty with { Id = new("gone") }, Checking, Recovering, Below);
        Publish(Above, Recovering, Below);
        Selected(Map, window.Refresh(), accepted ? HandoffFocus.FromClose : HandoffFocus.FromPane);
        Assert.AreEqual(Other, window.Space);
    }

    [TestMethod, DataRow(true, true), DataRow(false, true), DataRow(true, false), DataRow(false, false)]
    public void RetentionOrRecoveryCancelsThePendingSwitchEvenBetweenRepaints(bool recovered, bool coalesced)
    {
        using var window = OpenWindow();
        Publish(Alone, Below);
        var token = Selected(Left, window.Refresh()).Token;
        window.AttachmentEnded(token, Exited, true);
        Publish(Checking, Below);
        window.Refresh();
        Publish(recovered ? Project with { Tabs = [Run] } : Empty, Below);
        if (!coalesced)
        {
            window.Refresh();
            Assert.AreEqual(Work, window.Space);
            Assert.IsNull(window.Focus);
        }
        Publish(Below);
        Kept(window.Refresh());
        Assert.IsNull(window.Space);
    }

    [TestMethod]
    public void PersistentEmptySpaceStaysOpenAndNeverSelectsAnotherMachine()
    {
        using var window = OpenWindow();
        Publish(Alone, Above);
        var token = Selected(Left, window.Refresh()).Token;
        Publish(Empty, Above);
        Kept(window.Refresh());
        window.AttachmentEnded(token, Exited, true);
        Assert.AreEqual(Work, window.Space);
        Assert.IsNull(window.Focus);
        Publish(Alone);
        window.Refresh();
        token = Selected(Left, window.ChooseTab(Editor)).Token;
        window.AttachmentEnded(token, Exited, true);
        mux.Publish(mux.CurrentSnapshot.Next(Full, [RemoteMachine with { Spaces = [] }, Local], [new(Map, Home, "")], [], []));
        Kept(window.Refresh());
        Assert.AreEqual(Remote, window.Machine);
        Assert.IsNull(window.Space);
    }

    [TestMethod, DataRow(AttachmentEndKind.Detached), DataRow(AttachmentEndKind.Exited)]
    [DataRow(AttachmentEndKind.Unavailable), DataRow(AttachmentEndKind.Disconnected)]
    public void PruneBeforeConfirmationKeepsTheNearestOccupiedSpaceAboveOnlyForExitOrSilentDetach(AttachmentEndKind kind)
    {
        using var window = OpenWindow();
        Publish(Below, Above, Recovering, Alone);
        window.Refresh();
        var token = Selected(Left, window.EnterSpace(Remote, Work)).Token;
        if (kind != AttachmentEndKind.Exited) window.BeginCloseTab(Editor);
        Publish(Below, Above, Recovering);
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        var change = window.AttachmentEnded(token, kind == AttachmentEndKind.Detached ? Detached : new(kind, "Ended."), false);
        if (kind == AttachmentEndKind.Exited) Selected(First, change, HandoffFocus.None);
        else
        {
            mux.Closes[Editor].SetResult(new CloseResult.Accepted());
            if (kind == AttachmentEndKind.Detached) Selected(First, window.Refresh(), HandoffFocus.FromClose);
            else Kept(window.Refresh());
        }
        Kept(window.Refresh());
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RetiringStreamLossAfterRefusalCannotCompleteAPrunedClose(bool disconnected)
    {
        using var window = OpenWindow();
        Publish(Alone, Below);
        var token = Selected(Left, window.Refresh()).Token;
        window.BeginCloseTab(Editor);
        Publish(Below);
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        mux.Closes[Editor].SetResult(new CloseResult.Failed("No."));
        Kept(window.Refresh());
        var kind = disconnected ? AttachmentEndKind.Disconnected : AttachmentEndKind.Unavailable;
        Cleared(window.AttachmentEnded(token, new(kind, "Lost."), true), new NoticeTransition.Show("Lost.", NoticeScope.Pane));
        Assert.IsNull(window.Space);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void CreationSuppressesAnExitInEitherOrderEvenOnLaunchFailure(bool createFirst)
    {
        using var window = OpenWindow();
        Publish(Project);
        var token = Selected(Left, window.Refresh()).Token;
        if (createFirst) window.BeginCreateTab(Work);
        window.AttachmentEnded(token, Exited, true);
        if (!createFirst) window.BeginCreateTab(Work);
        mux.Launch.SetResult(new CreateResult.Failed("No."));
        Publish(Project with { Tabs = [Run] });
        Kept(window.Refresh(), new NoticeTransition.Show("No."));
        Assert.IsNull(window.Focus);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void StartingALaunchRevokesEvenAnAlreadyReleasedClose(bool pruned)
    {
        using var window = OpenWindow();
        Publish(Project, Below);
        window.Refresh();
        window.BeginCloseTab(Editor);
        if (pruned)
        {
            Publish(Below);
            Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        }
        window.BeginCreateSpace(Remote);
        mux.Launch.SetResult(new CreateResult.Failed("Failed."));
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        if (!pruned) Publish(Project with { Tabs = [Run] }, Below);
        Assert.IsFalse(window.Refresh().TerminalView is TerminalViewTransition.Select);
        Assert.IsNull(window.Focus);
    }

    static readonly SpaceSnapshot Moved = Below with { Tabs = [Edit with { SpaceId = Other }, .. Below.Tabs] };

    [TestMethod, DataRow(true), DataRow(false)]
    public void MoveWhileClosingRevokesHandoffEvenWhenRemovalOvertakesRepaint(bool coalesced)
    {
        using var window = OpenWindow();
        Publish(Project, Below);
        window.Refresh();
        window.BeginCloseTab(Editor);
        Publish(Project with { Tabs = [Run] }, Moved);
        if (!coalesced)
        {
            Kept(window.Refresh());
            Assert.AreEqual(Other, window.Space);
        }
        Publish(Project with { Tabs = [Run] }, Below);
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        Assert.IsNull(window.Focus);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RefusalAfterMoveLeavesTheNewStripEligibleForTheNextExit(bool retry)
    {
        using var window = OpenWindow();
        Publish(Project, Below);
        var token = Selected(Left, window.Refresh()).Token;
        window.BeginCloseTab(Editor);
        Publish(Project with { Tabs = [Run] }, Moved);
        mux.Closes[Editor].SetResult(new CloseResult.Failed("No."));
        if (retry)
        {
            window.Refresh();
            window.BeginCloseTab(Editor);
            mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        }
        Publish(Project with { Tabs = [Run] }, Below);
        Selected(Map, retry ? window.Refresh() : window.AttachmentEnded(token, Exited, false),
            retry ? HandoffFocus.FromClose : HandoffFocus.None);
    }

    [TestMethod]
    public void OvertakenMoveAwayAndBackStillAllowsExitIntoTheRememberedPane()
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Split, Run] });
        window.Refresh();
        window.FocusPane(Right);
        var token = Selected(Prompt, window.ChooseTab(Shell)).Token;
        Publish(Project with { Tabs = [Split] }, Below with { Tabs = [Run with { SpaceId = Other }] });
        Publish(Project with { Tabs = [Split, Run] });
        Kept(window.Refresh());
        window.AttachmentEnded(token, Exited, true);
        Publish(Project with { Tabs = [Split] });
        Selected(Right, window.Refresh(), HandoffFocus.FromPane);
    }

    [TestMethod, DataRow("drop"), DataRow("removed"), DataRow("layout"), DataRow("pruned")]
    public void LosingTheRouteOrLayoutCancelsHandoffEvenAfterReconnect(string loss)
    {
        using var window = OpenWindow();
        Publish(Project, Below);
        window.Refresh();
        window.BeginCloseTab(Editor);
        if (loss == "pruned")
        {
            Publish(Below);
            Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        }
        var before = mux.CurrentSnapshot;
        mux.Publish(loss switch {
            "layout" => before.Next(Full, [RemoteMachine with { Spaces = [], Settling = true }], [], [], []),
            "removed" => before.Next(Full, [], [], [], []),
            _ => Drop(before)
        });
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        Publish(Project with { Tabs = [Run] }, Below);
        Assert.IsFalse(window.Refresh().TerminalView is TerminalViewTransition.Select);
        Assert.IsNull(window.Focus);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void ShutdownClearsCloseSlotsAndTimersAndSilencesLateWakes(bool dispose)
    {
        using var window = OpenWindow();
        Publish(Project);
        window.Refresh();
        window.BeginCloseTab(Editor);
        window.BeginCloseTab(Shell);
        if (!dispose)
        {
            mux.Publish(MultiplexerSnapshot.Ended("Offline."));
            Cleared(window.Refresh(), new NoticeTransition.Show("Offline.", NoticeScope.Pane));
        }
        window.Dispose();
        int before = wakes;
        clock.Advance(TimeSpan.FromMinutes(1));
        foreach (var rpc in mux.Closes.Values) rpc.SetResult(new CloseResult.Disconnected());
        Assert.AreEqual(before, wakes);
        Assert.IsFalse(window.IsClosingTab(Editor));
        Assert.IsFalse(window.IsClosingTab(Shell));
        Assert.IsFalse(window.CanCloseTab(Shell));
    }

    [TestMethod]
    public void StartupFailureStaysInTheSidebar()
    {
        using var window = OpenWindow();
        mux.Publish(MultiplexerSnapshot.Ended("Offline."));
        Cleared(window.Refresh(), new NoticeTransition.Show("Offline."));
    }

    [TestMethod]
    public void PartialSplitTeardownKeepsTheTabLabelAndTracksTheLastLiveLeaves()
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Split, Run] });
        window.Refresh();
        window.BeginCloseTab(Editor);
        Publish(Project with { Tabs = [Edit with { Layout = new PaneNode(First) }, Run] });
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        clock.Advance(TimeSpan.FromSeconds(10));
        Kept(window.Refresh(), new NoticeTransition.Show("Still waiting to close this tab. Check the machine before trying again."));
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        mux.Publish(mux.CurrentSnapshot.Next(Full, [RemoteMachine with { Spaces = [Project with { Tabs = [Run] }] }],
            [new(Prompt, Remote, "")], [], [], disownedSessions: [First]));
        Assert.IsFalse(window.Refresh().TerminalView is TerminalViewTransition.Select);
        Assert.IsNull(window.Focus);
    }

    [TestMethod]
    public void CoalescedSlowRepliesClearTheNoticeThatReachedTheWindow()
    {
        using var window = OpenWindow();
        Publish(Strip);
        window.Refresh();
        window.BeginCloseTab(Shell);
        window.BeginCloseTab(NewTab);
        clock.Advance(TimeSpan.FromSeconds(10));
        var shown = Assert.IsInstanceOfType<NoticeTransition.Show>(window.Refresh().Notice);
        mux.Closes[Shell].SetResult(new CloseResult.Accepted());
        mux.Closes[NewTab].SetResult(new CloseResult.Accepted());
        Kept(window.Refresh(), new NoticeTransition.Clear(shown.Message));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void LiveDisownmentDuringPartialTeardownRevokesAnAcceptedSplitClose(bool focusedLeaf)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Split, Run] });
        window.Refresh();
        window.BeginCloseTab(Editor);
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        var survivor = focusedLeaf ? Right : Left;
        var partial = Project with { Tabs = [Edit with { Layout = new PaneNode(survivor) }, Run] };
        mux.Publish(mux.CurrentSnapshot.Next(Full, [RemoteMachine with { Spaces = [partial] }],
            [new(survivor, Remote, ""), new(Prompt, Remote, "")], [], [], disownedSessions: [focusedLeaf ? Left : Right]));
        Publish(Project with { Tabs = [Run] });
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        Assert.IsNull(window.Focus);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void ARefusedBackgroundCloseReconcilesTheTabIfItBecameSelected(bool streamLoss)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Run, Split] });
        window.Refresh();
        window.BeginCloseTab(Editor);
        var token = Selected(Left, window.ChooseTab(Editor)).Token;
        if (streamLoss)
            window.AttachmentEnded(token, new(AttachmentEndKind.Disconnected, "Stream lost."), false);
        else
        {
            Publish(Project with { Tabs = [Run, Edit with { Layout = new PaneNode(Right) }] });
            Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
            window.AttachmentEnded(token, Detached, true);
        }
        mux.Closes[Editor].SetResult(new CloseResult.Failed("Busy."));
        if (streamLoss) Kept(window.Refresh());
        else Selected(Right, window.Refresh(), HandoffFocus.FromPane,
            notice: new NoticeTransition.Show("Could not confirm closing this tab. Busy."));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void SlowCloseNamesTheCurrentPaneOrTheCapturedLocatorAfterRemoval(bool removed)
    {
        using var window = OpenWindow();
        Publish(Project);
        window.Refresh();
        window.BeginCloseTab(Editor);
        if (removed) Publish(Project with { Tabs = [Run] });
        else Publish(Project with { Tabs = [Edit with { Layout = new PaneNode(Right) }, Run] },
            Below with { Tabs = [Third with { SpaceId = Other, Layout = new PaneNode(Left) }] });
        window.Refresh();
        clock.Advance(TimeSpan.FromSeconds(10));
        var label = removed ? "remote/river" : "remote/cloud";
        Kept(window.Refresh(), new NoticeTransition.Show($"Still waiting to close {label}. Check the machine before trying again."));
    }

    [TestMethod]
    public void RecoveringTheSameTabAfterAnEmptyRevisionRevokesTheEarlierAcceptance()
    {
        using var window = OpenWindow();
        Publish(Alone, Below);
        window.Refresh();
        window.BeginCloseTab(Editor);
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        Publish(Checking, Below);
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        Publish(Alone, Below);
        Publish(Below);
        Kept(window.Refresh());
        Assert.IsNull(window.Space);
    }

    [TestMethod]
    public void ColdMountLosingPlacementCannotEraseAnOutstandingClose()
    {
        using var window = OpenWindow();
        Publish(Project);
        var token = Selected(Left, window.Refresh()).Token;
        window.BeginCloseTab(Editor);
        Publish(Project with { Tabs = [Run] });
        Kept(window.Refresh());
        window.TerminalViewHostingFailed(token, "No longer placed.");
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        Selected(Prompt, window.Refresh(), HandoffFocus.FromClose);
    }

    [TestMethod]
    public void ExecutionRouteRecoveryAfterARepaintRestoresOnlyTheOriginalPane()
    {
        using var window = OpenWindow();
        var executor = Local with { Spaces = [] };
        var owner = RemoteMachine with { Spaces = [Alone] };
        var live = Connecting.Next(Full, [owner, executor], [new(Left, Home, "")], [], [], launch: new(Remote));
        mux.Publish(live);
        var token = Selected(Left, window.Refresh()).Token;
        var offline = live.Next(Full, [owner with { Spaces = [] }, executor with { State = MachineState.Unavailable }], [], [], []);
        mux.Publish(offline);
        Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        window.AttachmentEnded(token, Detached, false);
        mux.Publish(offline.Next(Full, live.Machines, live.Sessions.Values, [], []));
        Selected(Left, window.Refresh(), renew: true);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void SelectedCloseFeedbackSurvivesSwitchingTabsOrPanesInTheSameSpace(bool switchPane)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Split, Run] });
        window.Refresh();
        window.BeginCloseTab(Editor);
        if (switchPane) window.FocusPane(Right); else window.ChooseTab(Shell);

        clock.Advance(TimeSpan.FromSeconds(10));
        Kept(window.Refresh(), new NoticeTransition.Show("Still waiting to close this tab. Check the machine before trying again."));
        mux.Closes[Editor].SetResult(new CloseResult.Failed("Busy."));
        Kept(window.Refresh(), new NoticeTransition.Show("Could not confirm closing this tab. Busy."));
        Assert.AreEqual(switchPane ? Right : Prompt, window.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CloseAcceptanceFollowsTheTabAfterChangingPanesOrReturningToIt(bool switchPane)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Split, Run] });
        var original = Selected(Left, window.Refresh()).Token;
        window.BeginCloseTab(Editor);
        if (switchPane) window.FocusPane(Right);
        else
        {
            window.ChooseTab(Shell);
            window.ChooseTab(Editor);
        }
        Kept(window.AttachmentEnded(original, Exited, true));
        mux.Closes[Editor].SetResult(new CloseResult.Accepted());
        Publish(Project with { Tabs = [Run] });
        Selected(Prompt, window.Refresh(), HandoffFocus.FromClose);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RefusalAfterAFailedLaunchAllowsALaterIndependentExit(bool createFirst)
    {
        using var window = OpenWindow();
        Publish(Project);
        var token = Selected(Left, window.Refresh()).Token;
        if (createFirst) window.BeginCreateTab(Work);
        window.BeginCloseTab(Editor);
        if (!createFirst) window.BeginCreateSpace(Remote);
        mux.Launch.SetResult(new CreateResult.Failed("Launch failed."));
        mux.Closes[Editor].SetResult(new CloseResult.Failed("Busy."));
        Kept(window.Refresh(), new NoticeTransition.Show("Could not confirm closing remote/river. Busy."));

        window.AttachmentEnded(token, Exited, true);
        Publish(Project with { Tabs = [Run] });
        Selected(Prompt, window.Refresh(), HandoffFocus.FromPane);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RefusalAfterDisownmentRestoresHandoffOnlyForASurvivingSplit(bool wholeTab)
    {
        using var window = OpenWindow();
        Publish(Project with { Tabs = [Split, Run] });
        var token = Selected(Left, window.Refresh()).Token;
        window.BeginCloseTab(Editor);
        var remaining = Project with { Tabs = [Run] };
        mux.Publish(mux.CurrentSnapshot.Next(Full, [RemoteMachine with { Spaces = [wholeTab ? remaining : Project] }],
            wholeTab ? [new(Prompt, Remote, "")] : [new(Left, Remote, ""), new(Prompt, Remote, "")],
            [], [], disownedSessions: wholeTab ? [Left, Right] : [Right]));
        mux.Closes[Editor].SetResult(new CloseResult.Failed("Busy."));
        if (wholeTab) Assert.IsInstanceOfType<TerminalViewTransition.Release>(window.Refresh().TerminalView);
        else Kept(window.Refresh(), new NoticeTransition.Show("Could not confirm closing this tab. Busy."));

        Publish(remaining); // The disownment edge is gone before the attachment reports its exit.
        var change = window.AttachmentEnded(token, Exited, true);
        if (wholeTab)
        {
            Cleared(change, new NoticeTransition.Show("Program exited.", NoticeScope.Pane));
            Assert.IsNull(window.Focus);
        }
        else Selected(Prompt, change, HandoffFocus.FromPane);
    }
}
