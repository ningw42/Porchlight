using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class SelectedTabExitTests
{
    static readonly Machine Host = new("core-a", "host", "connected", true);
    static readonly TerminalSpace Work = new("sp1", "Work"), Other = new("sp2", "Other");
    static TerminalRef Tab(string id) => new(Host.Id, id);
    static MachineDirectory Catalog(params string[] ids) => new([Host], ids.Select(id => new LiveTerminal(id, null, Work)).ToArray());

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
        var moved = new MachineDirectory([Host], [new("t1", null, Other), new("t3", null, Other), .. Catalog("t2").Terminals]);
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
    [DataRow("t2", "t3", true, HandoffFocus.FromPane)]
    [DataRow("t2", "t3", false, HandoffFocus.None)]
    [DataRow("t3", "t2", true, HandoffFocus.FromPane)]
    [DataRow("t3", "t2", false, HandoffFocus.None)]
    public void StreamFirstHandsOffAtRemoval(string departing, string neighbor, bool focused, HandoffFocus expectedFocus)
    {
        var exit = new SelectedTabExit(Tab(departing), Work.Id);
        var strip = new[] { Tab("t1"), Tab("t2"), Tab("t3") };
        exit.StreamEnded(EndKind.Exited, paneFocused: focused);
        Assert.IsNull(exit.Reconcile(Catalog("t1", "t2", "t3"), strip));
        var remaining = Catalog(strip.Where(tab => tab.Address != departing).Select(tab => tab.Address).ToArray());
        Assert.AreEqual(new TabHandoff(Tab(neighbor), expectedFocus), exit.Reconcile(remaining, strip));
    }

    [TestMethod]
    public void StreamFirstWaitsForRemovalAndNeverLeavesTheSpace()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.StreamEnded(EndKind.Exited, paneFocused: true);
        Assert.IsNull(exit.Reconcile(Catalog("t1"), [Tab("t1")]));
        Assert.AreEqual(new TabHandoff(null), exit.Reconcile(new([Host], [new("t2", null, Other)]), [Tab("t1")]));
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
    [DataRow(false)]
    [DataRow(true)]
    public void RefusedKillAfterAMoveLeavesTheNewSpaceEligibleForTheNextExit(bool retry)
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        var moved = new MachineDirectory([Host], [new("t1", null, Other), new("t3", null, Other), .. Catalog("t2").Terminals]);
        exit.BeginKill();
        exit.ObservePlacement(moved);
        Assert.IsNull(exit.Reconcile(moved, [Tab("t1"), Tab("t2")])); // Refusal handler refreshes the strip first.
        exit.KillRefused();
        if (retry) { exit.BeginKill(); exit.KillAccepted(); }
        else exit.StreamEnded(EndKind.Exited, paneFocused: false);
        var removed = new MachineDirectory([Host], moved.Terminals.Skip(1).ToArray());
        exit.ObservePlacement(removed); // No intervening live repaint.
        Assert.AreEqual(new TabHandoff(Tab("t3"), retry ? HandoffFocus.FromSelection : HandoffFocus.None),
            exit.Reconcile(removed, [Tab("t1"), Tab("t3")]));
    }

    [TestMethod]
    public void OvertakenLiveRepaintDoesNotDisableALaterExitInTheSettledSpace()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        var moving = new MachineDirectory([Host], [new("t1", null, Other)]);
        var settled = Catalog("t1", "t2");
        exit.ObservePlacement(moving);
        exit.ObservePlacement(settled);
        Assert.IsNull(exit.Reconcile(moving, [Tab("t1")])); // UI is one revision behind.
        Assert.IsNull(exit.Reconcile(settled, [Tab("t1")]));
        exit.StreamEnded(EndKind.Exited, paneFocused: false);
        Assert.AreEqual(new TabHandoff(Tab("t2")), exit.Reconcile(Catalog("t2"), [Tab("t1"), Tab("t2")]));
    }

    [TestMethod]
    public void MoveAndRemovalInOneRepaintCannotFollowFromTheStaleStrip()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        exit.ObservePlacement(new([Host], [new("t1", null, Other), .. Catalog("t2").Terminals]));
        var removed = Catalog("t2");
        exit.ObservePlacement(removed); // No UI reconciliation between the two directory revisions.
        exit.KillAccepted();
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(removed, [Tab("t1"), Tab("t2")]));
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
