using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void SelectingAnExactPaneExpandsItsOwnerAndRestoresReadyFocusOnce(bool mapped, bool covered)
    {
        using var selection = OpenSelection();
        var ui = new RecordingWindowUI { Card = covered ? new() : null, ReadyPane = Right, Machines = { [Remote] = false } };
        var operations = ui.CreateOperations(selection);

        Invoke(operations, mapped, static window => window.SelectPane(Right));

        Assert.AreEqual(Remote, selection.Machine); // Right executes on Home but belongs to Lab.
        Assert.AreEqual(Build, selection.Tab);
        Assert.AreEqual(Right, selection.Focus);
        var selected = Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView);
        Assert.AreEqual(Right, selected.Pane);
        CollectionAssert.AreEqual(covered
            ? new[] { "apply", "dismiss", "focus leaf", "other:9 True" }
            : new[] { "apply", "other:9 True", "focus leaf" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void AStalePaneLeavesTheCardAndPendingLaunchAloneUntilAnExactReselection(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.BeginCreateTab(Work);
        var (ui, operations) = CoveredWindow(selection);
        RemoveShell(mux);
        selection.Refresh();

        Invoke(operations, mapped, static window => window.SelectPane(Prompt));

        CollectionAssert.AreEqual(new[] { "That terminal is no longer available." }, ui.Events);
        Assert.IsNotNull(ui.Card);
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsTrue(selection.AwaitingCreatedSelection);

        Invoke(operations, mapped, static window => window.SelectPane(WorkSession));

        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(ui.Changes.Single().TerminalView);
        Assert.IsFalse(selection.AwaitingCreatedSelection);
        CollectionAssert.AreEqual(new[] { "That terminal is no longer available.", "apply", "dismiss", "clear stale" }, ui.Events);
    }

    static (NotificationCenter Center, FakeInAppChannel Card, FakeSystemChannel System) NoticeChannels(FakeMultiplexer mux)
    {
        var card = new FakeInAppChannel();
        var system = new FakeSystemChannel();
        return (new(mux, card, system), card, system);
    }

    static readonly WindowPresence Away = new(false, false, true, false, null);
    static AgentAttention Notice(TerminalSessionId session) =>
        new(session, AttentionKind.Done, null, new("Agent", "tool"), "Lab", "Work", "Done");

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReleasingDismissOnAnOldNoticeCannotWithdrawAnEqualReplacement(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (center, card, system) = NoticeChannels(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection, notifications: center);
        mux.Queue(new AttentionChange.Raised(Notice(Right)));
        center.Sync(Away);
        var pressed = card.View!.Top;
        var replacement = pressed with { };
        mux.Queue(new AttentionChange.Raised(replacement));
        center.Sync(Away);

        Invoke(operations, mapped, window => window.DismissNotice(pressed));
        Assert.AreSame(replacement, card.View!.Top);
        Assert.IsEmpty(system.Withdrawals);

        Invoke(operations, mapped, window => window.DismissNotice(replacement));
        Assert.IsNull(card.View);
        Assert.AreEqual(Right, system.Withdrawals.Single());
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void ANoticeWithdrawsOnceAndSelectsTheExactPaneBeforeRestoringTheWindow(bool mapped, bool background)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (center, card, system) = NoticeChannels(mux);
        var ui = new RecordingWindowUI { Card = new(), IsActive = !background, Machines = { [Remote] = false } };
        var operations = ui.CreateOperations(selection, notifications: center);
        mux.Queue(new AttentionChange.Raised(Notice(Right)));
        center.Sync(Away);
        system.OnWithdraw = () => ui.Events.Add("withdraw");
        card.OnRender = () => ui.Events.Add("notice");

        Invoke(operations, mapped, window => window.ActivateNotice(Right, background));

        Assert.AreEqual(Right, system.Withdrawals.Single());
        Assert.IsNull(card.View);
        Assert.AreEqual(Right, selection.Focus);
        Assert.AreEqual(Right, Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView).Pane);
        string[] expected = ["withdraw", "notice", "apply", "dismiss", "other:9 True"];
        CollectionAssert.AreEqual(background ? expected.Append("foreground").Append("focus leaf").ToArray() : expected, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ANoticeOvertakingTheRepaintSelectsTheNewPlacementInOneTransition(bool mapped)
    {
        var mux = Catalog();
        using var selection = OpenSelection(mux);
        var center = new NotificationCenter(mux, new FakeInAppChannel());
        var ui = new RecordingWindowUI { Card = new() };
        var operations = ui.CreateOperations(selection, notifications: center);
        var split = NavigationCatalog().CurrentSnapshot;
        mux.Publish(selection.Snapshot.Next(split.Capabilities, split.Machines, split.Sessions.Values, [], []));

        Invoke(operations, mapped, static window => window.ActivateNotice(Right));

        Assert.AreSame(mux.CurrentSnapshot, ui.Changes.Single().Snapshot);
        Assert.AreEqual(Right, Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView).Pane);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss" }, ui.Events);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(selection.Refresh().TerminalView);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReplacedSessionCannotSelectTheNewOccupantEvenBeforeTheRepaint(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        var live = selection.Snapshot;
        var lab = live.FindSpace(Lab)!;
        var replacement = new TerminalSessionId("new occupant");
        var shell = live.FindTab(Shell)! with { Layout = new PaneNode(replacement) };
        mux.Publish(live.Next(live.Capabilities,
            [Local, Empty with { Spaces = [lab with { Tabs = [shell, live.FindTab(Build)!] }] }],
            [.. live.Sessions.Values.Where(s => s.Id != Prompt), new(replacement, Remote, "")], [], []));

        Invoke(operations, mapped, static window => window.SelectPane(Prompt));

        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsNotNull(ui.Card);
        CollectionAssert.AreEqual(new[] { "That terminal is no longer available." }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReentrantNoticeClicksValidatePlacementAtDeliveryAndNeverSelectASubstitute(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (center, card, system) = NoticeChannels(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection, notifications: center);
        mux.Queue(new AttentionChange.Raised(Notice(Prompt)));
        mux.Queue(new AttentionChange.Raised(Notice(Right)));
        center.Sync(Away);
        card.OnRender = () =>
        {
            card.OnRender = null;
            Invoke(operations, mapped, static window => window.ActivateNotice(Prompt, fromBackground: true));
            Assert.IsEmpty(ui.Events);
            RemoveShell(mux);
        };

        Invoke(operations, mapped, static window => window.ActivateNotice(Right));

        CollectionAssert.AreEqual(new[] { Right, Prompt }, system.Withdrawals);
        Assert.IsNull(card.View);
        Assert.AreEqual(Right, selection.Focus);
        CollectionAssert.AreEqual(new[] { "apply", "That terminal is no longer available.", "foreground" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void AFailedNoticeJumpKeepsTheCardAndDoesNotForegroundOrFocus(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var center = new NotificationCenter(mux, new FakeInAppChannel());
        var ui = new RecordingWindowUI { Card = new(), ReadyPane = Right };
        var operations = ui.CreateOperations(selection, notifications: center);
        ui.Rendering = () => throw new InvalidOperationException("Render failed");

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            Invoke(operations, mapped, static window => window.ActivateNotice(Right, fromBackground: true)));
        Assert.IsNotNull(ui.Card);
        Assert.IsEmpty(ui.Events);

        ui.Rendering = null;
        Invoke(operations, mapped, static window => window.SelectPane(Right));
        Assert.AreEqual(Right, Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView).Pane);
        CollectionAssert.AreEqual(new[] { "apply", "dismiss", "focus leaf" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ClosingDuringSelectionSuppressesForegroundAndFurtherNoticeActions(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var card = new FakeInAppChannel();
        var center = new NotificationCenter(mux, card);
        var ui = new RecordingWindowUI { Card = new() };
        var operations = ui.CreateOperations(selection, notifications: center);
        var notice = Notice(Left);
        mux.Queue(new AttentionChange.Raised(notice));
        center.Sync(Away);
        ui.Rendering = () => ui.IsClosing = true;

        Invoke(operations, mapped, static window => window.ActivateNotice(Right, fromBackground: true));
        Invoke(operations, mapped, static window => window.SelectPane(Prompt));
        Invoke(operations, mapped, window => window.DismissNotice(notice));
        Invoke(operations, mapped, static window => window.ActivateNotice(Left));

        Assert.AreSame(notice, card.View!.Top);
        Assert.IsNotNull(ui.Card);
        Assert.AreEqual(Right, selection.Focus);
        CollectionAssert.AreEqual(new[] { "apply" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ActivationDuringAnotherRenderWaitsToWithdrawAndNavigate(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var card = new FakeInAppChannel();
        var center = new NotificationCenter(mux, card);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection, notifications: center);
        var notice = Notice(Right);
        mux.Queue(new AttentionChange.Raised(notice));
        center.Sync(Away);
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            Invoke(operations, mapped, static window => window.ActivateNotice(Right, fromBackground: true));
        };

        operations.SelectPane(Prompt);
        Assert.AreSame(notice, card.View?.Top);
        Assert.AreEqual(Prompt, selection.Focus);

        ui.Deferred!();
        Assert.IsNull(card.View);
        Assert.AreEqual(Right, selection.Focus);
        CollectionAssert.AreEqual(new[] { "defer", "apply", "apply", "foreground", "focus leaf" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ADelayedToastRestoresTheWindowWithoutReplacingTheDisconnectStatus(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var center = new NotificationCenter(mux, new FakeInAppChannel());
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection, notifications: center);
        mux.Publish(MultiplexerSnapshot.Ended("Lost connection"));
        ui.Apply(selection.Refresh());
        selection.Dispose();

        Invoke(operations, mapped, static window => window.ActivateNotice(Right, fromBackground: true));

        Assert.AreEqual(new NoticeTransition.Show("Lost connection", NoticeScope.Pane), ui.Changes.Single().Notice);
        CollectionAssert.AreEqual(new[] { "apply", "foreground" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ActivationDuringRenderKeepsItsPlaceAheadOfDismissalReplacementAndLaterClicks(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (center, card, system) = NoticeChannels(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection, notifications: center);
        var other = Notice(Left);
        var original = Notice(Right);
        mux.Queue(new AttentionChange.Raised(other));
        mux.Queue(new AttentionChange.Raised(original));
        center.Sync(Away);
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            Invoke(operations, mapped, static window => window.ActivateNotice(Right));
            Invoke(operations, mapped, window => window.DismissNotice(other));
        };

        operations.SelectPane(Prompt);
        var replacement = original with { };
        mux.Queue(new AttentionChange.Raised(replacement));
        center.Sync(Away);
        Invoke(operations, mapped, static window => window.ActivateNotice(WorkSession));
        ui.Deferred!();

        CollectionAssert.AreEqual(new[] { Right, Left }, system.Withdrawals);
        Assert.AreSame(replacement, card.View?.Top);
        CollectionAssert.AreEqual(new[] { Prompt, Right, WorkSession },
            ui.Changes.Select(change => ((TerminalViewTransition.Select)change.TerminalView).Pane).ToArray());
        Assert.AreEqual(WorkSession, selection.Focus);
    }

    [TestMethod]
    [DataRow("exited", false)]
    [DataRow("exited", true)]
    [DataRow("backstage", false)]
    [DataRow("backstage", true)]
    [DataRow("offline", false)]
    [DataRow("offline", true)]
    [DataRow("ended", false)]
    [DataRow("ended", true)]
    [DataRow("foreign", false)]
    [DataRow("foreign", true)]
    public void StaleNoticeClicksCannotSelectASiblingOrAnUnplacedSession(string cause, bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (center, card, system) = NoticeChannels(mux);
        var ui = new RecordingWindowUI { Card = new() };
        var operations = ui.CreateOperations(selection, notifications: center);
        var notice = Notice(Right);
        mux.Queue(new AttentionChange.Raised(notice));
        center.Sync(Away);
        var live = mux.CurrentSnapshot;
        var sibling = live.FindTab(Build)! with { Layout = new PaneNode(Left) };
        var lab = live.FindSpace(Lab)! with { Tabs = [sibling] };
        var owner = Empty with { Spaces = [lab] };
        var sessions = live.Sessions;
        mux.Publish(cause switch {
            "ended" => MultiplexerSnapshot.Ended("Disconnected"),
            "offline" => live.Next(default, [Local, Offline], [sessions[WorkSession]], [], []),
            "backstage" => live.Next(default, [Local, owner], [sessions[WorkSession], sessions[Left], sessions[Right]],
                [new(Right, Remote)], []),
            _ => live.Next(default, [Local, owner], [sessions[WorkSession], sessions[Left]], [], [])
        });
        // Both clicks overtake the queued repaint. An ended connection owns its own diagnostic.
        var target = cause == "foreign" ? new TerminalSessionId("another-window") : Right;
        Invoke(operations, mapped, window => window.ActivateNotice(target));
        Invoke(operations, mapped, window => window.ActivateNotice(target, fromBackground: true));

        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsNotNull(ui.Card);
        Assert.AreSame(cause == "foreign" ? notice : null, card.View?.Top);
        CollectionAssert.AreEqual(cause == "foreign" ? Array.Empty<TerminalSessionId>() : new[] { Right }, system.Withdrawals);
        CollectionAssert.AreEqual(cause == "ended" ? new[] { "foreground" }
            : new[] { "That terminal is no longer available.", "foreground" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task ShutdownClearsEvenADeferredNoticeQueueWithoutReplayingItsClick(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (center, card, system) = NoticeChannels(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection, notifications: center);
        mux.Queue(new AttentionChange.Raised(Notice(Right)));
        center.Sync(Away);
        ui.Rendering = () => Invoke(operations, mapped, static window => window.ActivateNotice(Right));
        operations.SetSidebarOpen(false);

        await center.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        ui.Deferred!();

        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsNull(card.View);
        Assert.AreEqual(1, system.Clears);
        Assert.IsEmpty(system.Withdrawals);
        Assert.IsEmpty(ui.Changes);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void PaneRequestsLeaveLaunchAndDisconnectDiagnosticsAlone(bool mapped)
    {
        var ui = new RecordingWindowUI { Card = new() };
        Invoke(ui.CreateOperations(), mapped, static window => window.SelectPane(Right));
        var mux = new FakeMultiplexer(MultiplexerSnapshot.Connecting(0, "Starting"));
        using var selection = OpenSelection(mux);
        var operations = ui.CreateOperations(selection, notifications: new(mux, new FakeInAppChannel()));
        Invoke(operations, mapped, static window => window.SelectPane(Right));
        Invoke(operations, mapped, static window => window.ActivateNotice(Right));

        var live = NavigationCatalog().CurrentSnapshot;
        mux.Publish(selection.Snapshot.Next(live.Capabilities, live.Machines, live.Sessions.Values, [], []));
        Invoke(operations, mapped, static window => window.SelectPane(new("missing")));
        selection.Refresh();
        mux.Publish(MultiplexerSnapshot.Ended("Lost connection"));
        Invoke(operations, mapped, static window => window.SelectPane(Right));
        selection.Refresh();
        selection.Dispose();
        Invoke(operations, mapped, static window => window.SelectPane(Right));

        Assert.IsNotNull(ui.Card);
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void PaneAndNoticeActionsStayLocalDuringAnotherWindowsRender(bool mapped)
    {
        var first = NavigationCatalog();
        var second = NavigationCatalog();
        using var left = OpenSelection(first);
        using var right = OpenSelection(second);
        var (leftCenter, leftCard, leftToasts) = NoticeChannels(first);
        var (rightCenter, rightCard, rightToasts) = NoticeChannels(second);
        var leftUI = new RecordingWindowUI();
        var rightUI = new RecordingWindowUI();
        var a = leftUI.CreateOperations(left, notifications: leftCenter);
        var b = rightUI.CreateOperations(right, notifications: rightCenter);
        var shared = Notice(Left);
        foreach (var mux in new[] { first, second })
        {
            mux.Queue(new AttentionChange.Raised(Notice(Right)));
            mux.Queue(new AttentionChange.Raised(shared));
        }
        leftCenter.Sync(Away);
        rightCenter.Sync(Away);
        leftUI.Rendering = () =>
        {
            Invoke(b, mapped, static window => window.SelectPane(Prompt));
            Invoke(b, mapped, window => window.DismissNotice(shared));
            Invoke(b, mapped, static window => window.ActivateNotice(Right, fromBackground: true));
        };

        a.SelectPane(Left);

        Assert.AreEqual(Left, left.Focus);
        Assert.AreSame(shared, leftCard.View?.Top);
        Assert.IsEmpty(leftToasts.Withdrawals);
        CollectionAssert.AreEqual(new[] { "apply" }, leftUI.Events);
        Assert.AreEqual(Right, right.Focus);
        Assert.IsNull(rightCard.View);
        CollectionAssert.AreEqual(new[] { Left, Right }, rightToasts.Withdrawals);
        CollectionAssert.AreEqual(new[] { "apply", "apply", "foreground", "focus leaf" }, rightUI.Events);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void AutomaticCardDismissalDuringApplyStillHandsOffToTheExactReadyOrColdPane(bool mapped, bool ready)
    {
        using var selection = OpenSelection();
        var (ui, operations) = CoveredWindow(selection);
        // Applying the new snapshot loses the card's machine. Focus was outside the
        // card, so automatic dismissal does not restore or schedule pane focus.
        ui.Rendering = () =>
        {
            ui.Card = null;
            ui.ReadyPane = ready ? Right : null;
        };

        Invoke(operations, mapped, static window => window.SelectPane(Right));

        Assert.AreEqual(Right, selection.Focus);
        CollectionAssert.AreEqual(new[] { "apply", "focus leaf" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ExplicitPaneFocusSupersedesTheAutomaticSplitHandoffInTheSameFold(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.FocusPane(Left);
        var live = selection.Snapshot;
        var remaining = live.FindTab(Build)! with { Layout = new PaneNode(Right) };
        var lab = live.FindSpace(Lab)! with { Tabs = [remaining] };
        mux.Publish(live.Next(default, [Local, Empty with { Spaces = [lab] }],
            [live.Sessions[WorkSession], live.Sessions[Right]], [], []));
        var ui = new RecordingWindowUI();

        Invoke(ui.CreateOperations(selection), mapped, static window => window.SelectPane(Right));

        var change = Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView);
        Assert.AreEqual(Right, change.Pane);
        Assert.AreEqual(HandoffFocus.FromSelection, change.Focus);
        Assert.IsFalse(change.Renew);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void RefocusingAMovedPaneAfterOwnerOrExecutorReconnectRenewsItsView(bool owner, bool removed)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.FocusPane(Right); // Remote owns the layout; Home executes Right.
        var live = selection.Snapshot;
        var interrupted = owner
            ? live.Next(default, removed ? [Local] : [Local, Offline], [live.Sessions[WorkSession]], [], [])
            : live.Next(default, removed ? [Empty] : [Empty, Local with { State = MachineState.Unavailable, Spaces = [] }], [], [], []);
        mux.Publish(interrupted);
        var shell = live.FindTab(Shell)! with { Layout = new PaneNode(Right) };
        var build = live.FindTab(Build)! with { Layout = new PaneNode(Left) };
        var lab = live.FindSpace(Lab)! with { Tabs = [shell, build] };
        mux.Publish(interrupted.Next(default, [Local, Empty with { Spaces = [lab] }],
            [live.Sessions[WorkSession], live.Sessions[Left], live.Sessions[Right]], [], []));
        var ui = new RecordingWindowUI();

        ui.CreateOperations(selection).SelectPane(Right);

        Assert.AreEqual(Shell, selection.Tab);
        var change = Assert.IsInstanceOfType<TerminalViewTransition.Select>(ui.Changes.Single().TerminalView);
        Assert.AreEqual(Right, change.Pane);
        Assert.AreEqual(HandoffFocus.FromSelection, change.Focus);
        Assert.IsTrue(change.Renew);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(selection.Refresh().TerminalView);
    }
}
