using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public class SelectedTabExitTests
{
    static readonly Machine Host = new("core-a", "host", "connected", true);
    static readonly TerminalSpace Work = new("sp1", "Work"), Other = new("sp2", "Other");
    static TerminalRef Tab(string id) => new(Host.Id, id);
    static MachineDirectory Layout(TerminalSpace[] spaces, IReadOnlyList<LiveTerminal> terminals,
        TerminalSpace? checking = null, Machine? remote = null) => new(remote == null ? [Host] : [Host, remote], terminals) {
        LayoutSpaces = new Dictionary<string, TerminalSpace[]> { [Host.Id] = spaces },
        PendingPrunes = new HashSet<(string, string)>(checking == null ? [] : [(Host.Id, checking.Id)])
    };
    static MachineDirectory Moved() => new([Host], [new(Host, "t1", null, Other), new(Host, "t3", null, Other), .. Catalog("t2").Terminals]);
    static MachineDirectory Catalog(params string[] ids) => new([Host], ids.Select(id => new LiveTerminal(Host, id, null, Work)).ToArray());

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AcceptedKillAndRemovalInEitherOrderFallBackToTheLeft(bool acceptedFirst)
    {
        var exit = new SelectedTabExit(Tab("t3"), Work.Id);
        var before = Catalog("t1", "t2", "t3");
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
            before = Catalog("t1", "t2");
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
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: true);
        if (!createFirst) exit.CreatingShell = true;
        exit.CreatingShell = false; // Even if launch failed, do not resurrect that handoff.
        Assert.AreEqual(new TabHandoff(null), exit.Reconcile(Catalog("t2"), Catalog("t1", "t2")));
    }

    [TestMethod]
    public void ALayoutMoveWhileClosingRevokesWithoutSelectingInEitherSpace()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        var moved = Moved();
        Assert.IsNull(exit.Reconcile(moved, Catalog("t1", "t2")));
        exit.KillAccepted();
        Assert.AreEqual(new TabHandoff(null), exit.Reconcile(new([Host], moved.Terminals.Skip(1).ToArray()), moved));
    }

    [TestMethod]
    [DataRow(AttachmentEndKind.Disconnected)]
    [DataRow(AttachmentEndKind.Unavailable)]
    public void OnlyAnAlreadyAcceptedKillSurvivesStreamLoss(AttachmentEndKind kind)
    {
        foreach (bool accepted in new[] { false, true })
        {
            var exit = new SelectedTabExit(Tab("t1"), Work.Id);
            exit.BeginKill();
            if (accepted) exit.KillAccepted();
            Assert.IsNull(exit.Reconcile(Catalog("t1", "t2"), Catalog("t1", "t2")));
            exit.StreamEnded(kind, paneFocused: true);
            if (!accepted) exit.KillAccepted(); // Too late to revive a lost attachment.
            Assert.AreEqual(accepted ? new TabHandoff(Tab("t2"), HandoffFocus.FromSelection) : null,
                exit.Reconcile(Catalog("t2"), Catalog("t1", "t2")));
        }
    }

    [TestMethod]
    [DataRow(false, AttachmentEndKind.Exited)]
    [DataRow(true, AttachmentEndKind.Exited)]
    [DataRow(true, AttachmentEndKind.Disconnected)]
    public void RefusalIsNotAnExitAndDoesNotDiscardACapturedSlot(bool removedFirst, AttachmentEndKind kind)
    {
        var exit = new SelectedTabExit(Tab("t2"), Work.Id);
        var before = Catalog("t1", "t2", "t3");
        var remaining = Catalog("t1", "t3");
        exit.BeginKill();
        Assert.IsNull(exit.Reconcile(removedFirst ? remaining : Catalog("t1", "t2", "t3"), before));
        exit.KillRefused();
        if (removedFirst) before = remaining;
        Assert.IsNull(exit.Reconcile(remaining, before));
        exit.StreamEnded(kind, paneFocused: false);
        Assert.AreEqual(kind == AttachmentEndKind.Exited ? new TabHandoff(Tab("t3")) : null, exit.Reconcile(remaining, remaining));
    }

    [TestMethod]
    [DataRow("t2", "t3", true, HandoffFocus.FromPane)]
    [DataRow("t2", "t3", false, HandoffFocus.None)]
    [DataRow("t3", "t2", true, HandoffFocus.FromPane)]
    [DataRow("t3", "t2", false, HandoffFocus.None)]
    public void StreamFirstHandsOffAtRemoval(string departing, string neighbor, bool focused, HandoffFocus expectedFocus)
    {
        var exit = new SelectedTabExit(Tab(departing), Work.Id);
        var strip = Catalog("t1", "t2", "t3");
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: focused);
        Assert.IsNull(exit.Reconcile(Catalog("t1", "t2", "t3"), strip));
        var remaining = Catalog(strip.Terminals.Where(tab => tab.Target.LocalId != departing).Select(tab => tab.Target.LocalId).ToArray());
        Assert.AreEqual(new TabHandoff(Tab(neighbor), expectedFocus), exit.Reconcile(remaining, strip));
    }

    [TestMethod]
    public void StreamFirstFollowsTheNearestSurvivingSpaceBelowEvenWhenAnEarlierRowAlsoDisappears()
    {
        var above = new TerminalSpace("above", "Above");
        var empty = new TerminalSpace("empty", "Recovering");
        var last = new TerminalSpace("last", "Last");
        var live = new LiveTerminal[] { new(Host, "t2", null, above), new(Host, "t3", null, Other), new(Host, "t4", null, last) };
        var before = Layout([above, new("gone", "Gone"), new("old", "Old"), Work, empty, Other, last], [.. live, new(Host, "t1", null, Work)]);
        var after = Layout([above, empty, Other, last], live);
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: true);
        Assert.IsNull(exit.Reconcile(before, before));
        Assert.AreEqual(new TabHandoff(null, HandoffFocus.FromPane, Other), exit.Reconcile(after, before));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void PruningBeforeConfirmationKeepsTheNearestLiveSpaceAbove(bool kill)
    {
        var first = new TerminalSpace("first", "First");
        var empty = new TerminalSpace("empty", "Recovering");
        var before = Layout([first, Other, empty, Work], [new(Host, "t1", null, Work), new(Host, "t2", null, Other), new(Host, "t3", null, first)]);
        var after = Layout([first, Other, empty], before.Terminals.Skip(1).ToArray());
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        if (kill) exit.BeginKill();
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(after, before));
        if (kill) exit.KillAccepted();
        else exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: false);
        Assert.AreEqual(new TabHandoff(null, kill ? HandoffFocus.FromSelection : HandoffFocus.None, Other),
            exit.Reconcile(after, after));
        Assert.IsNull(exit.Reconcile(after, after));
    }

    static (MachineDirectory Before, MachineDirectory Checking) LastTabUnderReview()
    {
        var before = new MachineDirectory([Host], [new(Host, "t1", null, Work), new(Host, "t2", null, Other)]);
        var checking = Layout([Work, Other], [new(Host, "t2", null, Other)], checking: Work);
        return (before, checking);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void ConfirmationWhileTheLastSavedTabIsBeingCheckedWaitsForPruning(bool kill)
    {
        var (before, checking) = LastTabUnderReview();
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        if (kill) { exit.BeginKill(); exit.KillAccepted(); }
        else exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: true);
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(checking, before));
        var pruned = new MachineDirectory([Host], checking.Terminals);
        Assert.AreEqual(new TabHandoff(null, kill ? HandoffFocus.FromSelection : HandoffFocus.FromPane, Other),
            exit.Reconcile(pruned, checking));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void ASettledEmptySpaceOrArrivingLiveTabCancelsThePendingSpaceSwitch(bool recovered)
    {
        var (before, checking) = LastTabUnderReview();
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: true);
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(checking, before));
        var settled = new MachineDirectory([Host], recovered ? [new(Host, "t3", null, Work), .. checking.Terminals] : checking.Terminals) {
            LayoutSpaces = checking.LayoutSpaces
        };
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(settled, checking));
        Assert.IsNull(exit.Reconcile(new([Host], checking.Terminals), settled));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RetentionOrRecoveryBetweenRepaintsCannotArmALaterBackgroundPrune(bool recovered)
    {
        var (before, checking) = LastTabUnderReview();
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: true);
        exit.ObservePlacement(checking);
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(checking, before));
        exit.ObservePlacement(new([Host], recovered ? [new(Host, "t3", null, Work), .. checking.Terminals] : checking.Terminals) {
            LayoutSpaces = checking.LayoutSpaces
        });
        var pruned = new MachineDirectory([Host], checking.Terminals);
        exit.ObservePlacement(pruned);
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(pruned, checking));
    }

    [TestMethod]
    public void AnEmptySavedSpaceCannotRedirectInputToItsLiveTwinOnAnotherMachine()
    {
        var remote = new Machine("core-b", "studio", "connected", false);
        var before = Layout([Work, Other], [new(Host, "t1", null, Work), new(remote, "t2", null, Other)], remote: remote);
        var after = Layout([Other], [new(remote, "t2", null, Other)], remote: remote);
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: true);
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(after, before));
    }

    [TestMethod, DataRow(AttachmentEndKind.Disconnected), DataRow(AttachmentEndKind.Unavailable)]
    public void StreamLossAfterPruningNeverCompletesARefusedClose(AttachmentEndKind kind)
    {
        var before = new MachineDirectory([Host], [new(Host, "t1", null, Work), new(Host, "t2", null, Other)]);
        var after = new MachineDirectory([Host], [new(Host, "t2", null, Other)]);
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(after, before));
        exit.KillRefused();
        exit.StreamEnded(kind, paneFocused: true);
        Assert.IsNull(exit.Reconcile(after, after));
    }

    [TestMethod, DataRow(AttachmentEndKind.Detached, true), DataRow(AttachmentEndKind.Unavailable, false),
        DataRow(AttachmentEndKind.Disconnected, false)]
    public void OnlySilentDetachPreservesAPendingCloseAfterSpacePrune(AttachmentEndKind kind, bool follows)
    {
        var before = Layout([Work, Other], [new(Host, "t1", null, Work), new(Host, "t2", null, Other)]);
        var after = Layout([Other], [new(Host, "t2", null, Other)]);
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(after, before));
        exit.StreamEnded(kind, paneFocused: true);
        exit.KillAccepted();
        Assert.AreEqual(follows ? new TabHandoff(null, HandoffFocus.FromSelection, Other) : null, exit.Reconcile(after, after));
    }

    [TestMethod]
    public void LaunchIntentCancelsAnArmedSpaceHandoffEvenIfLaunchFails()
    {
        var before = new MachineDirectory([Host], [new(Host, "t1", null, Work), new(Host, "t2", null, Other)]);
        var after = new MachineDirectory([Host], [new(Host, "t2", null, Other)]);
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(after, before));
        exit.CreatingShell = true;
        exit.CreatingShell = false;
        exit.KillAccepted();
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(after, after));
    }

    [TestMethod]
    public void TheLastOrderBeforePruningWinsEvenWhenTheWindowMissesAnInsertion()
    {
        var above = new TerminalSpace("above", "Above");
        var before = Layout([above, Work], [new(Host, "t1", null, Work), new(Host, "t2", null, above)]);
        var checking = Layout([above, Work, Other], [new(Host, "t2", null, above), new(Host, "t3", null, Other)], checking: Work);
        var pruned = new MachineDirectory([Host], checking.Terminals);
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.ObservePlacement(before);
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: false);
        exit.ObservePlacement(checking);
        exit.ObservePlacement(pruned);
        Assert.AreEqual(new TabHandoff(null, HandoffFocus.None, Other), exit.Reconcile(pruned, before));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void RouteLossWithoutConfirmationKeepsTheViewerButCancelsFollow(bool awaitingLayout)
    {
        var before = Catalog("t1", "t2");
        var unavailable = new MachineDirectory([awaitingLayout ? Host : Host with { State = "unreachable" }], []) {
            ExpectsLayouts = awaitingLayout
        };
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        Assert.IsNull(exit.Reconcile(unavailable, before));
        exit.KillAccepted();
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(Catalog("t2"), before));
    }

    [TestMethod]
    public void RouteLossCancelsAnAlreadyReleasedViewerWithoutWaitingForTheKillReply()
    {
        var before = Catalog("t1");
        var pruned = new MachineDirectory([Host], []);
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        Assert.AreEqual(TabHandoff.ReleaseViewerAndWait, exit.Reconcile(pruned, before));
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(new([], []), pruned));
        exit.KillAccepted();
        Assert.IsNull(exit.Reconcile(Catalog("t2"), pruned));
    }

    [TestMethod]
    public void LosingTheOwningRouteDoesNotFollowOnAReplacementOrAfterReconnect()
    {
        foreach (var other in new[] { Host with { State = "unreachable" }, Host with { Id = "core-b" } })
        {
            var exit = new SelectedTabExit(Tab("t1"), Work.Id);
            exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: false);
            var handoff = exit.Reconcile(new([other], Catalog("t1", "t2").Terminals), Catalog("t1", "t2"));
            Assert.AreEqual(new TabHandoff(null), handoff);
            Assert.IsNull(exit.Reconcile(Catalog("t2"), Catalog("t1", "t2")));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RefusedKillAfterAMoveLeavesTheNewSpaceEligibleForTheNextExit(bool retry)
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        var moved = Moved();
        exit.BeginKill();
        exit.ObservePlacement(moved);
        Assert.IsNull(exit.Reconcile(moved, Catalog("t1", "t2"))); // Refusal handler refreshes the strip first.
        exit.KillRefused();
        if (retry) { exit.BeginKill(); exit.KillAccepted(); }
        else exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: false);
        var removed = new MachineDirectory([Host], moved.Terminals.Skip(1).ToArray());
        exit.ObservePlacement(removed); // No intervening live repaint.
        Assert.AreEqual(new TabHandoff(Tab("t3"), retry ? HandoffFocus.FromSelection : HandoffFocus.None),
            exit.Reconcile(removed, moved));
    }

    [TestMethod]
    public void OvertakenLiveRepaintDoesNotDisableALaterExitInTheSettledSpace()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        var moving = new MachineDirectory([Host], [new(Host, "t1", null, Other)]);
        var settled = Catalog("t1", "t2");
        exit.ObservePlacement(moving);
        exit.ObservePlacement(settled);
        Assert.IsNull(exit.Reconcile(moving, Catalog("t1"))); // UI is one revision behind.
        Assert.IsNull(exit.Reconcile(settled, moving));
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: false);
        Assert.AreEqual(new TabHandoff(Tab("t2")), exit.Reconcile(Catalog("t2"), Catalog("t1", "t2")));
    }

    [TestMethod]
    public void MoveAndRemovalInOneRepaintCannotFollowFromTheStaleStrip()
    {
        var exit = new SelectedTabExit(Tab("t1"), Work.Id);
        exit.BeginKill();
        exit.ObservePlacement(new([Host], [new(Host, "t1", null, Other), .. Catalog("t2").Terminals]));
        var removed = Catalog("t2");
        exit.ObservePlacement(removed); // No UI reconciliation between the two directory revisions.
        exit.KillAccepted();
        Assert.AreEqual(TabHandoff.Revoke, exit.Reconcile(removed, Catalog("t1", "t2")));
    }

    [TestMethod]
    public void CatalogFirstPreservesTheOutgoingSlotUntilTheStreamConfirmsExit()
    {
        var exit = new SelectedTabExit(Tab("t2"), Work.Id);
        var remaining = Catalog("t1", "t3");
        Assert.IsNull(exit.Reconcile(remaining, Catalog("t1", "t2", "t3")));
        exit.StreamEnded(AttachmentEndKind.Exited, paneFocused: true);
        Assert.AreEqual(new TabHandoff(Tab("t3"), HandoffFocus.FromPane), exit.Reconcile(remaining, remaining));
        Assert.IsNull(exit.Reconcile(remaining, remaining));
    }
}
