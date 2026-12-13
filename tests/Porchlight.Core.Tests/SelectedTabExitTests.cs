using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class SelectedTabExitTests
{
    static readonly Machine Host = new("core-a", "host", "connected", true);
    static readonly TerminalSpace Work = new("sp1", "Work");
    static TerminalRef Tab(string id) => new(Host.Id, id);
    static MachineDirectory Catalog(params string[] ids) => new([Host], ids.Select(id => new LiveTerminal(id, null) { Space = Work }).ToArray());

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AcceptedKillAndRemovalInEitherOrderFallBackToTheLeft(bool acceptedFirst)
    {
        var exit = new SelectedTabExit(Tab("t3"), Work.Id);
        var before = new[] { Tab("t1"), Tab("t2"), Tab("t3") };
        exit.BeginKill();
        if (acceptedFirst)
        {
            exit.KillAccepted();
            Assert.IsNull(exit.Reconcile(Catalog("t1", "t2", "t3"), before));
            exit.BeginKill();
            exit.KillRefused(); // A refused retry does not undo the first reply.
        }
        else
        {
            Assert.IsNull(exit.Reconcile(Catalog("t1", "t2"), before));
            exit.KillAccepted();
            before = [Tab("t1"), Tab("t2")];
        }
        Assert.AreEqual(new TabHandoff(Tab("t2"), HandoffFocus.FromSelection), exit.Reconcile(Catalog("t1", "t2"), before));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void PendingCreationPreventsEvenAnIntermediateHandoff(bool createFirst)
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        if (createFirst) exit.CreatingShell = true;
        else exit.BeginKill();
        exit.StreamEnded(EndKind.Exited, paneFocused: true);
        if (!createFirst) exit.CreatingShell = true;
        exit.CreatingShell = false; // Even if launch failed, do not resurrect that handoff.
        Assert.AreEqual(new TabHandoff(null), exit.Reconcile(Catalog("t2"), [Tab("t1"), Tab("t2")]));
    }

    [TestMethod]
    public void ALayoutMoveWhileClosingRevokesWithoutSelectingInEitherSpace()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        var moved = new MachineDirectory([Host], [new("t1", null), new("t3", null), .. Catalog("t2").Terminals]);
        Assert.IsNull(exit.Reconcile(moved, [Tab("t1"), Tab("t2")]));
        exit.KillAccepted();
        Assert.AreEqual(new TabHandoff(null), exit.Reconcile(new([Host], moved.Terminals.Skip(1).ToArray()), [Tab("t1"), Tab("t3")]));
    }

    [TestMethod]
    [DataRow(EndKind.Disconnected)]
    [DataRow(EndKind.Detached)]
    public void OnlyAnAlreadyAcceptedKillSurvivesStreamLoss(EndKind kind)
    {
        foreach (bool accepted in new[] { false, true })
        {
            var exit = new SelectedTabExit(Tab("t1"), Work.Id);
            exit.BeginKill();
            if (accepted) exit.KillAccepted();
            Assert.IsNull(exit.Reconcile(Catalog("t1", "t2"), [Tab("t1"), Tab("t2")]));
            exit.StreamEnded(kind, paneFocused: true);
            if (!accepted) exit.KillAccepted(); // Too late to revive a lost attachment.
            Assert.AreEqual(accepted ? new TabHandoff(Tab("t2"), HandoffFocus.FromSelection) : null,
                exit.Reconcile(Catalog("t2"), [Tab("t1"), Tab("t2")]));
        }
    }

    [TestMethod]
    [DataRow(false, EndKind.Exited)]
    [DataRow(true, EndKind.Exited)]
    [DataRow(true, EndKind.Disconnected)]
    public void RefusalIsNotAnExitAndDoesNotDiscardACapturedSlot(bool removedFirst, EndKind kind)
    {
        var exit = new SelectedTabExit(Tab("t2"), Work.Id);
        var before = new[] { Tab("t1"), Tab("t2"), Tab("t3") };
        var remaining = Catalog("t1", "t3");
        exit.BeginKill();
        Assert.IsNull(exit.Reconcile(removedFirst ? remaining : Catalog("t1", "t2", "t3"), before));
        exit.KillRefused();
        if (removedFirst) before = [Tab("t1"), Tab("t3")];
        Assert.IsNull(exit.Reconcile(remaining, before));
        exit.StreamEnded(kind, paneFocused: false);
        Assert.AreEqual(kind == EndKind.Exited ? new TabHandoff(Tab("t3")) : null, exit.Reconcile(remaining, []));
    }

    [TestMethod]
    public void StreamFirstWaitsForRemovalAndNeverLeavesTheSpace()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.StreamEnded(EndKind.Exited, paneFocused: true);
        Assert.IsNull(exit.Reconcile(Catalog("t1"), [Tab("t1")]));
        Assert.AreEqual(new TabHandoff(null), exit.Reconcile(new([Host], [new("t2", null)]), [Tab("t1")]));
    }

    [TestMethod]
    public void LosingTheOwningRouteDoesNotFollowOnAReplacementOrAfterReconnect()
    {
        foreach (var other in new[] { Host with { State = "unreachable" }, Host with { Id = "core-b" } })
        {
            var exit = new SelectedTabExit(Tab("t1"), Work.Id);
            exit.StreamEnded(EndKind.Exited, paneFocused: false);
            var handoff = exit.Reconcile(new([other], Catalog("t1", "t2").Terminals), [Tab("t1"), Tab("t2")]);
            Assert.AreEqual(new TabHandoff(null), handoff);
            Assert.IsNull(exit.Reconcile(Catalog("t2"), [Tab("t1"), Tab("t2")]));
        }
    }

    [TestMethod]
    public void MoveAndRemovalInOneRepaintCannotFollowFromTheStaleStrip()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        exit.ObservePlacement(new([Host], [new("t1", null), .. Catalog("t2").Terminals]));
        var removed = Catalog("t2");
        exit.ObservePlacement(removed); // No UI reconciliation between the two directory revisions.
        exit.KillAccepted();
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(removed, [Tab("t1"), Tab("t2")]));
    }

    [TestMethod]
    public void NavigationOrGatewayCancellationIgnoresLateRepliesAndStreamCompletion()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        Assert.IsNull(exit.Reconcile(Catalog("t2"), [Tab("t1"), Tab("t2")]));
        exit.Cancel();
        exit.KillAccepted();
        exit.StreamEnded(EndKind.Exited, paneFocused: true);
        Assert.IsNull(exit.Reconcile(Catalog("t2"), []));
    }

    [TestMethod]
    public void CatalogFirstPreservesTheOutgoingSlotUntilTheStreamConfirmsExit()
    {
        var exit = new SelectedTabExit(Tab("t2"), Work.Id);
        var remaining = Catalog("t1", "t3");
        Assert.IsNull(exit.Reconcile(remaining, [Tab("t1"), Tab("t2"), Tab("t3")]));
        exit.StreamEnded(EndKind.Exited, paneFocused: true);
        Assert.AreEqual(new TabHandoff(Tab("t3"), HandoffFocus.FromPane), exit.Reconcile(remaining, [Tab("t1"), Tab("t3")]));
        Assert.IsNull(exit.Reconcile(remaining, []));
    }
}
