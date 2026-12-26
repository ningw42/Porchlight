using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    [TestMethod, DataRow(false), DataRow(true)]
    public void SettingsActivationFollowsResolutionAndWindowLifetimeNotConnection(bool mapped)
    {
        var mux = Catalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI { SettingsReady = false };
        var operations = ui.CreateOperations(selection);
        void Open() => Invoke(operations, mapped, static window => window.OpenSettings());

        Assert.IsFalse(operations.CanOpenSettings);
        Open();
        Assert.IsEmpty(ui.Events);

        ui.SettingsReady = true;
        Assert.IsTrue(operations.CanOpenSettings);
        Open();
        CollectionAssert.AreEqual(new[] { "settings" }, ui.Events);

        mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        selection.Refresh();
        selection.Dispose();
        Assert.IsTrue(operations.CanOpenSettings);
        Open();
        ui.IsClosing = true;
        Open();

        Assert.IsFalse(operations.CanOpenSettings);
        CollectionAssert.AreEqual(new[] { "settings", "settings" }, ui.Events);
        Assert.IsEmpty(mux.Requests);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void PaneStatusDismissalPreservesUnrelatedAndNewerFeedback(bool mapped)
    {
        var ui = new RecordingWindowUI { SettingsReady = false };
        var operations = ui.CreateOperations();
        var newer = new NoticeTransition.Show("Detached.", NoticeScope.Pane);
        // Local guidance, a different notice and an earlier instance with identical copy.
        foreach (var source in new NoticeTransition.Show?[] { null, new("Program exited."), newer with { } })
        {
            ui.ShowStatus(source);
            ui.WindowNotice = newer;
            Invoke(operations, mapped, static window => window.DismissPaneStatus());
            Assert.IsNull(ui.VisiblePaneStatus);
            Assert.AreSame(newer, ui.WindowNotice);
        }
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void OneShotPaneStatusDismissalLeavesBackstageAndAgentAttentionAlone(bool mapped)
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var (center, notices, system) = NoticeChannels(mux);
        mux.Queue(new AttentionChange.Raised(Notice(Right)));
        center.Sync(Away);
        var queued = notices.View!.Top;
        var ui = new RecordingWindowUI { Card = new() };
        var operations = ui.CreateOperations(selection, notifications: center);
        operations.SetSidebarOpen(false);
        ui.ShowStatus(new(WindowOperations.StaleSessionNotice));
        ui.Events.Clear();

        Invoke(operations, mapped, static window => window.DismissPaneStatus());

        Assert.IsNull(ui.WindowNotice);
        Assert.IsFalse(ui.PaneStatusVisible);
        Assert.IsFalse(ui.IsSidebarOpen);
        Assert.IsNotNull(ui.Card);
        Assert.AreSame(queued, notices.View!.Top);
        Assert.IsEmpty(system.Withdrawals);
        CollectionAssert.AreEqual(new[] { "clear pane status" }, ui.Events);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void PaneStatusDismissalOnlyClearsTheDisplayedNoticeEvenAfterDisconnect(bool mapped)
    {
        var mux = Catalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        void Dismiss() => Invoke(operations, mapped, static window => window.DismissPaneStatus());

        var hidden = new NoticeTransition.Show(WindowOperations.StaleSessionNotice);
        ui.ShowStatus(hidden, inPane: false);
        Dismiss();
        Assert.AreSame(hidden, ui.WindowNotice);
        Assert.IsEmpty(ui.Events);

        mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        var disconnected = (NoticeTransition.Show)selection.Refresh().Notice;
        selection.Dispose();
        ui.ShowStatus(disconnected);
        Dismiss();
        Dismiss();
        Assert.IsNull(ui.VisiblePaneStatus);
        Assert.IsNull(ui.WindowNotice);

        ui.ShowStatus(disconnected);
        ui.IsClosing = true;
        Dismiss();
        Assert.IsNotNull(ui.VisiblePaneStatus);
        Assert.AreSame(disconnected, ui.WindowNotice);
        CollectionAssert.AreEqual(new[] { "clear pane status" }, ui.Events);
        Assert.IsEmpty(mux.Requests);
    }
}
