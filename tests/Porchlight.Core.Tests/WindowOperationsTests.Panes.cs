using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void SelectingAnExactPaneExpandsItsOwnerAndRestoresReadyFocusOnce(bool mapped, bool covered)
    {
        using var selection = OpenSelection();
        var ui = new RecordingWindowUI { Card = covered ? new() : null, ActiveReadyPane = Right, Machines = { [Remote] = false } };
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
        var ui = new RecordingWindowUI { Card = new(), Machines = { [Remote] = false } };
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
        var ui = new RecordingWindowUI { Card = new(), ActiveReadyPane = Right };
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
}
