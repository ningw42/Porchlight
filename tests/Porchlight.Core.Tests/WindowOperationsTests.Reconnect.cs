using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    static MachineSnapshot Offline => Empty with { State = MachineState.Unavailable, OfflineGuidance = "Check network." };
    static readonly MachineSnapshot Paused = new(new("cloud/4"), "Lab", false, MachineState.NeedsAttention, "Paused", null, []);

    static FakeMultiplexer ReconnectCatalog() => new(MultiplexerSnapshot.Connecting(0)
        .Next(default, [Local, Offline, Paused], [new(WorkSession, Home, "")], [], []));

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReconnectTargetsOnlyTheRequestedMachineAndKeepsTheCoveredPane(bool mapped)
    {
        var mux = ReconnectCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        var card = ui.Card;
        ui.SettingsReady = false;
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            Assert.IsFalse(operations.CanReconnectMachine(Remote));
            Assert.IsTrue(operations.CanReconnectMachine(Paused.Id));
            Invoke(operations, mapped, static window => window.ReconnectMachine(Paused.Id));
        };

        Assert.IsTrue(operations.CanReconnectMachine(Remote));
        Invoke(operations, mapped, static window => window.ReconnectMachine(Remote));

        Assert.AreEqual(Remote, mux.Reconnects.Keys.Single());
        CollectionAssert.AreEqual(new[] { "apply" }, ui.Events);
        var change = ui.Changes.Single();
        Assert.AreSame(mux.CurrentSnapshot, change.Snapshot);
        Assert.IsInstanceOfType<TerminalViewTransition.Keep>(change.TerminalView);
        Assert.IsInstanceOfType<NoticeTransition.Keep>(change.Notice);
        Assert.AreSame(card, ui.Card);
        Assert.AreEqual(WorkSession, selection.Focus);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReconnectSuppressesDuplicatesAcrossInputsButNotOtherMachines(bool mapped)
    {
        var mux = ReconnectCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        Invoke(operations, mapped, static window => window.ReconnectMachine(Remote));
        var first = mux.Reconnects[Remote];
        Invoke(operations, !mapped, static window => window.ReconnectMachine(Remote));
        Invoke(operations, mapped, static window => window.ReconnectMachine(Paused.Id));

        CollectionAssert.AreEqual(new[] { "apply", "apply" }, ui.Events);
        Assert.AreSame(first, mux.Reconnects[Remote]);
        Assert.IsFalse(operations.CanReconnectMachine(Paused.Id));
        mux.Reconnects[Paused.Id].SetResult(new ReconnectResult.Accepted());
        Assert.IsFalse(operations.CanReconnectMachine(Paused.Id));
        selection.Refresh();
        Assert.IsTrue(operations.CanReconnectMachine(Paused.Id));
        Assert.IsFalse(operations.CanReconnectMachine(Remote));
        Assert.AreEqual(MachineState.NeedsAttention, selection.Snapshot.FindMachine(Paused.Id)!.State);
    }

    [TestMethod]
    public void ReconnectingTheSameMachineInAnotherWindowIsIndependentEvenDuringRender()
    {
        var leftMux = ReconnectCatalog();
        var rightMux = ReconnectCatalog();
        using var first = OpenSelection(leftMux);
        using var second = OpenSelection(rightMux, browse: true);
        var (left, leftOperations) = CoveredWindow(first);
        var (right, rightOperations) = CoveredWindow(second);
        var leftCard = left.Card;
        var rightCard = right.Card;
        var reconnectRight = Map(rightOperations, static window => window.ReconnectMachine(Remote));
        left.Rendering = () =>
        {
            Assert.IsFalse(leftOperations.CanReconnectMachine(Remote));
            Assert.IsTrue(rightOperations.CanReconnectMachine(Remote));
            Press(reconnectRight);
        };

        leftOperations.ReconnectMachine(Remote);

        Assert.AreEqual(Remote, leftMux.Reconnects.Keys.Single());
        Assert.AreEqual(Remote, rightMux.Reconnects.Keys.Single());
        Assert.AreSame(leftMux.CurrentSnapshot, left.Changes.Single().Snapshot);
        Assert.AreSame(rightMux.CurrentSnapshot, right.Changes.Single().Snapshot);
        Assert.AreSame(leftCard, left.Card);
        Assert.AreSame(rightCard, right.Card);
        Assert.AreEqual(WorkSession, first.Focus);
        Assert.AreEqual(Work, second.Space);
        Assert.IsNull(second.Tab);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReconnectRetryClearsTheRefusalAndRestoresOfflineGuidance(bool mapped)
    {
        var mux = new FakeMultiplexer(MultiplexerSnapshot.Connecting(0).Next(default, [Offline], [], [], []));
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        Invoke(operations, mapped, static window => window.ReconnectMachine(Remote));
        Assert.AreEqual("Check network.", selection.OfflineGuidance);
        mux.Reconnects[Remote].SetResult(new ReconnectResult.Failed("Refused."));
        Assert.AreEqual(new NoticeTransition.Show("Refused."), selection.Refresh().Notice);
        Assert.IsNull(selection.OfflineGuidance);
        Assert.IsTrue(operations.CanReconnectMachine(Remote));

        Invoke(operations, !mapped, static window => window.ReconnectMachine(Remote));

        CollectionAssert.AreEqual(new[] { "apply", "apply" }, ui.Events);
        Assert.AreEqual(new NoticeTransition.Clear("Refused."), ui.Changes.Last().Notice);
        Assert.AreEqual("Check network.", selection.OfflineGuidance);
        Assert.IsFalse(operations.CanReconnectMachine(Remote));
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public void ReconnectRechecksTheExactTargetAndWindowLifetimeAtInvocation(bool mapped, bool closing)
    {
        var mux = ReconnectCatalog();
        using var selection = OpenSelection(mux);
        var (ui, operations) = CoveredWindow(selection);
        Assert.IsTrue(operations.CanReconnectMachine(Remote));

        // A different eligible machine with the same display name is never a substitute.
        Show(Local, Paused);
        Reject();
        Show(Local, Empty, Paused);
        Reject();
        Show(Local, Empty with { State = MachineState.Connecting }, Paused);
        Reject();
        Show(Local, Offline, Paused);
        Assert.IsTrue(operations.CanReconnectMachine(Remote));
        if (closing) ui.IsClosing = true;
        else
        {
            mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
            selection.Refresh();
            Reject();
            selection.Dispose();
        }
        Reject();

        void Show(params MachineSnapshot[] machines)
        {
            var live = selection.Snapshot;
            mux.Publish(live.Next(default, machines, live.Sessions.Values, [], []));
            selection.Refresh();
        }

        void Reject()
        {
            Assert.IsFalse(operations.CanReconnectMachine(Remote));
            Invoke(operations, mapped, static window => window.ReconnectMachine(Remote));
            Assert.IsEmpty(mux.Reconnects);
            Assert.IsEmpty(ui.Events);
        }
    }
}
