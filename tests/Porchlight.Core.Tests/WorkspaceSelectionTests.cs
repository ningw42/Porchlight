using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public partial class WorkspaceSelectionTests
{
    readonly FakeTimeProvider clock = new();
    int wakes;
    readonly FakeMultiplexer mux = new(Connecting);
    WorkspaceSelection OpenWindow(bool browse = false) => new(mux, clock, () => wakes++, browse);

    [TestMethod]
    public void RefreshFoldsTheCursorThroughTheLatestRevisionAndDisposalStopsInvalidations()
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        mux.Publish(live);
        var latest = WithSplit(live);
        mux.Publish(latest);
        Assert.AreEqual(2, wakes);
        var change = window.Refresh();
        Assert.AreSame(latest, change.Snapshot);
        Assert.AreSame(latest, window.Snapshot);
        Assert.AreEqual(Prompt, Assert.IsInstanceOfType<ViewerTransition.Select>(change.Viewer).Pane);
        window.Dispose();
        mux.Publish(WithSplit(latest));
        Assert.AreEqual(2, wakes);
    }

    [TestMethod]
    public void DisposalKeepsOnlyTheObservedSnapshotNotTheCursorOrQueuedReplies()
    {
        using var window = OpenWindow();
        var observed = WritableWorkspace();
        mux.Publish(observed);
        window.Refresh();
        var reply = QueueReply(window);
        Assert.AreEqual(2, wakes); // The reply is posted but has not been folded.
        mux.Publish(WithSplit(observed));
        window.Dispose();
        var later = PublishLaterRevision();
        GC.Collect();
        Assert.IsFalse(mux.LastCursor!.IsAlive);
        Assert.IsFalse(reply.IsAlive);
        Assert.IsFalse(later.IsAlive);
        Assert.AreSame(observed, window.Snapshot);
        GC.KeepAlive(window);

        [MethodImpl(MethodImplOptions.NoInlining)]
        WeakReference QueueReply(WorkspaceSelection selection)
        {
            var failure = new CreateResult.Failed("Not available");
            mux.Launch.SetResult(failure);
            selection.BeginCreateSpace(Home);
            mux.Launch = new();
            return new(failure);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        WeakReference PublishLaterRevision()
        {
            var later = WithSplit(mux.CurrentSnapshot);
            mux.Publish(later);
            mux.Publish(WithSplit(later));
            return new(later);
        }
    }

    [TestMethod]
    public void DisposedSelectionDoesNotKeepTheLastPublishedHeadAlive()
    {
        var (window, head) = ReleasePublisher();
        GC.Collect();
        Assert.IsFalse(head.IsAlive);
        Assert.AreSame(Connecting, window.Snapshot);
        GC.KeepAlive(window);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WorkspaceSelection, WeakReference) ReleasePublisher()
        {
            var publisher = new FakeMultiplexer(Connecting);
            var window = new WorkspaceSelection(publisher, TimeProvider.System, () => _ = publisher.CurrentSnapshot);
            window.Dispose();
            publisher.Publish(WritableWorkspace());
            return (window, new(publisher.CurrentSnapshot));
        }
    }

    static ViewerTransition.Select Selected(TerminalSessionId pane, WorkspaceTransition change,
        HandoffFocus focus = HandoffFocus.FromSelection, bool renew = false, MachineId? expandMachine = null,
        TerminalSessionId? card = null, NoticeTransition? notice = null)
    {
        var selected = Assert.IsInstanceOfType<ViewerTransition.Select>(change.Viewer);
        Assert.AreEqual(pane, selected.Pane);
        Assert.AreNotEqual(default, selected.Token);
        Assert.AreEqual(focus, selected.Focus);
        Assert.AreEqual(renew, selected.Renew);
        Assert.AreEqual(expandMachine, selected.ExpandMachine);
        Assert.AreEqual(card, change.Card);
        Assert.AreEqual(notice ?? new NoticeTransition.Clear(), change.Notice);
        return selected;
    }

    static void Kept(WorkspaceTransition change, NoticeTransition? notice = null)
    {
        Assert.IsInstanceOfType<ViewerTransition.Keep>(change.Viewer);
        Assert.AreEqual(notice ?? new NoticeTransition.Keep(), change.Notice);
        Assert.IsNull(change.Card);
    }

    static void Cleared(WorkspaceTransition change, NoticeTransition? notice = null, TerminalSessionId? card = null)
    {
        Assert.IsInstanceOfType<ViewerTransition.Clear>(change.Viewer);
        Assert.AreEqual(notice ?? new NoticeTransition.Clear(), change.Notice);
        Assert.AreEqual(card, change.Card);
    }

    static readonly MultiplexerSnapshot Connecting = MultiplexerSnapshot.Connecting(1);
    static readonly MachineId Remote = new("violet"), Home = new("alder");
    static readonly SpaceId Work = new("forest"), Other = new("beach");
    static readonly TabId Editor = new("zulu"), Shell = new("alpha");
    static readonly TerminalSessionId Left = new("river"), Right = new("cloud"), Prompt = new("wind");
    static readonly TerminalSessionId Map = new("shore"), Child = new("ember");
    static readonly TabSnapshot Edit = new(Editor, Work, "Edit", "Edit", new PaneNode(Left));
    static readonly TabSnapshot Run = new(Shell, Work, "Run", "Run", new PaneNode(Prompt));
    static readonly SpaceSnapshot Project = new(Work, Remote, "Project", [Edit, Run]);
    static readonly MachineSnapshot RemoteMachine = new(Remote, "Remote", false, MachineState.Connected, "", null, [Project]);
    static readonly MachineSnapshot Local = new(Home, "Home", true, MachineState.Connected, "", null,
        [new(Other, Home, "Other", [new(new("chart"), Other, "Map", "Map", new PaneNode(Map))])]);
    static readonly TerminalSessionSnapshot[] BothMachines = [new(Left, Remote, ""), new(Prompt, Remote, ""), new(Map, Home, "")];

    [TestMethod]
    public void TransitionsRequireLiveIdentitiesAndExplicitViewerAndNoticeDecisions()
    {
        using var window = OpenWindow();
        mux.Publish(WithSplit(Connecting));
        var token = Selected(Prompt, window.Refresh()).Token;
        Assert.Throws<ArgumentException>(() => new ViewerTransition.Select(default, token));
        Assert.Throws<ArgumentException>(() => new ViewerTransition.Select(Left, token, ExpandMachine: default(MachineId)));
        Assert.Throws<ArgumentException>(() => new ViewerTransition.Select(Left, default));
        Assert.Throws<ArgumentException>(() => new NoticeTransition.Show(" "));
        Assert.Throws<ArgumentException>(() => new NoticeTransition.Clear(""));
        Assert.Throws<ArgumentNullException>(() => new WorkspaceTransition(Connecting, null!, new NoticeTransition.Keep()));
        Assert.Throws<ArgumentNullException>(() => new WorkspaceTransition(Connecting, new ViewerTransition.Clear(), null!));
        Assert.Throws<ArgumentException>(() => new WorkspaceTransition(Connecting, new ViewerTransition.Clear(), new NoticeTransition.Clear(), default(TerminalSessionId)));
        Assert.Throws<ArgumentException>(() => new WorkspaceTransition(Connecting, new ViewerTransition.Keep(), new NoticeTransition.Keep(), Child));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void DefaultLaunchPrefersLocalThenAdapterOrder(bool hasLocal)
    {
        using var window = OpenWindow();
        Kept(window.Refresh());
        var snapshot = Connecting.Next(default, [RemoteMachine, Local with { IsLocal = hasLocal }], BothMachines, [], []);
        mux.Publish(snapshot);
        Selected(hasLocal ? Map : Left, window.Refresh());
        Assert.AreEqual(hasLocal ? Home : Remote, window.Machine);
        Assert.AreEqual(hasLocal ? Other : Work, window.Space);
        Kept(window.Refresh());
    }

    [TestMethod]
    public void DefaultLaunchWithNoMachinesDoesNotReportARequestedMachine()
    {
        using var window = OpenWindow();
        var empty = Connecting.Next(default, [], [], [], []);
        mux.Publish(empty);
        Cleared(window.Refresh());
        Assert.IsNull(window.Machine);
        Kept(window.Refresh());
    }

    static readonly TabSnapshot Split = Edit with {
        Layout = new SplitNode(SplitDirection.Horizontal, .4, new PaneNode(Left), new PaneNode(Right))
    };
    static readonly MachineSnapshot Tiled = RemoteMachine with { Spaces = [Project with { Tabs = [Run, Split] }] };
    static MultiplexerSnapshot WithSplit(MultiplexerSnapshot previous, LaunchTarget? launch = null) =>
        previous.Next(default, [Tiled], [new(Left, Remote, ""), new(Right, Remote, ""), new(Prompt, Remote, "")], [], [], launch: launch);

    [TestMethod]
    public void EachWindowRemembersItsTabPerSpaceAndPanePerTabInSplitOrder()
    {
        var live = WithSplit(Connecting);
        using var window = OpenWindow();
        using var second = OpenWindow();
        mux.Publish(live);
        Selected(Prompt, window.Refresh());
        Selected(Left, window.ChooseTab(Editor));
        Selected(Right, window.FocusPane(Right));
        Selected(Prompt, window.ChooseTab(Shell));
        Selected(Right, window.ChooseTab(Editor));
        window.EnterSpace(Remote);
        Selected(Right, window.EnterSpace(Remote, Work));
        Assert.AreEqual(Editor, window.Tab);
        Kept(window.ChooseTab(new("gone")));
        Kept(window.FocusPane(new("absent")));
        Assert.AreEqual(Right, window.Focus);
        second.Refresh();
        Selected(Prompt, second.EnterSpace(Remote, Work));
        Selected(Left, second.ChooseTab(Editor));

        var closed = live.Next(default, [RemoteMachine with { Spaces = [Project with { Tabs = [Run, Edit] }] }],
            [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        mux.Publish(closed);
        window.Refresh();
        Selected(Left, window.EnterSpace(Remote, Work));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void MachineAndExactLaunchRespectBrowseAndPlaceTheExactSplitPane(bool browse)
    {
        using var normal = OpenWindow(browse);
        var machine = Connecting.Next(default, [Local, RemoteMachine], BothMachines, [], [], launch: new(Remote));
        mux.Publish(machine);
        var initial = normal.Refresh();
        if (browse) Cleared(initial); else Selected(Left, initial);
        Assert.AreEqual(Remote, normal.Machine);
        Assert.AreEqual(Work, normal.Space);

        using var exact = new WorkspaceSelection(new FakeMultiplexer(WithSplit(Connecting, new(Remote, Right, Exact: true))), clock, () => wakes++, browse);
        var entry = exact.Refresh();
        if (browse) Cleared(entry); else Selected(Right, entry);
        Assert.AreEqual(Work, exact.Space);
        Assert.AreEqual(browse ? null : Editor, exact.Tab);
        Assert.AreEqual(browse ? null : Right, exact.Focus);
    }

    [TestMethod, DataRow(MachineState.Connecting), DataRow(MachineState.Unavailable)]
    public void ExactLaunchOnAnOfflineMachineLeavesNoStaleNoticeWhenItConnects(MachineState state)
    {
        using var window = OpenWindow();
        var launch = new LaunchTarget(Remote, Right, Exact: true);
        var offline = Connecting.Next(default, [RemoteMachine with { State = state, Spaces = [], OfflineGuidance = "Offline" }],
            [], [], [], launch: launch);
        mux.Publish(offline);
        Cleared(window.Refresh());
        Assert.AreEqual(Remote, window.Machine);
        mux.Publish(WithSplit(offline, launch));
        Kept(window.Refresh());
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Focus);
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, true)]
    public void MissingOrMismatchedLaunchFailsImmediatelyDespiteUnrelatedPendingLayouts(bool unknownMachine, bool mismatch)
    {
        using var window = OpenWindow();
        var launch = new LaunchTarget(unknownMachine ? null : Remote, mismatch ? null : Child, Exact: true);
        var missing = Connecting.Next(default, [RemoteMachine with { Settling = true }],
            [new(Left, Remote, ""), new(Prompt, Remote, "")], [], [], launch: launch);
        mux.Publish(missing);
        Cleared(window.Refresh(), new NoticeTransition.Show(unknownMachine ? "The requested machine is not available."
            : "The requested terminal is not live on this machine."));
        Assert.AreEqual(launch.Machine, window.Machine);
        Assert.IsNull(window.Space);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(1, wakes);
        mux.Publish(WithSplit(missing));
        Kept(window.Refresh());
        Assert.IsNull(window.Focus);
    }

    static MultiplexerSnapshot CrossMachine(MultiplexerSnapshot previous, bool settling) =>
        previous.Next(default, [RemoteMachine, Local with { Settling = settling }],
            settling ? BothMachines : [.. BothMachines, new(Child, Remote, "")],
            settling ? [] : [new(Child, Home, Other, Map)], [], launch: new(Remote, Child, Exact: true, Settling: settling));

    MultiplexerSnapshot WaitForBackstageOrigin(WorkspaceSelection window)
    {
        var pending = CrossMachine(Connecting, settling: true);
        mux.Publish(pending);
        Kept(window.Refresh());
        Assert.AreEqual(Remote, window.Machine);
        clock.Advance(TimeSpan.FromSeconds(4));
        Kept(window.Refresh());
        return pending;
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ExactBackstageWaitsForItsOriginThenEntersThatSpaceOnce(bool browse)
    {
        using var window = OpenWindow(browse);
        var pending = WaitForBackstageOrigin(window);
        var live = CrossMachine(pending, settling: false);
        mux.Publish(live);
        var change = window.Refresh();
        if (browse) Cleared(change); else Selected(Map, change, card: Child);
        Assert.AreEqual(Home, window.Machine);
        Assert.AreEqual(Other, window.Space);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, wakes);
        Kept(window.Refresh());
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ExactBackstageWithoutSpaceLineageWaitsThenEntersOnlyTheOriginMachine(bool browse)
    {
        using var window = OpenWindow(browse);
        var pending = WaitForBackstageOrigin(window);
        mux.Publish(pending.Next(default, [RemoteMachine, Local], [.. BothMachines, new(Child, Remote, "")],
            [new(Child, Home)], [], launch: new(Remote, Child, Exact: true)));
        Cleared(window.Refresh(), card: browse ? null : Child);
        Assert.AreEqual(Home, window.Machine);
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Tab);
        Assert.IsNull(window.Focus);
        Kept(window.Refresh());
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void SettlingDeadlineWakesOnceWithoutRestartingOrRedirectingAnExactMiss(bool exact)
    {
        using var window = OpenWindow();
        var pending = exact ? CrossMachine(Connecting, settling: true) : Connecting.Next(default,
            [RemoteMachine with { Settling = true }], [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        mux.Publish(pending);
        Kept(window.Refresh());
        clock.Advance(TimeSpan.FromMilliseconds(exact ? 4999 : 2999));
        Kept(window.Refresh());
        Assert.AreEqual(1, wakes);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(2, wakes);
        var change = window.Refresh();
        if (exact) Cleared(change, new NoticeTransition.Show("The requested terminal is not live on this machine."));
        else Selected(Left, change);
        mux.Publish(CrossMachine(pending, settling: false));
        Kept(window.Refresh());
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(3, wakes);
    }

    public enum StartupAction { Space, Tab, Pane, Cancel, End, Dispose }

    [TestMethod]
    [DataRow(StartupAction.Space), DataRow(StartupAction.Tab), DataRow(StartupAction.Pane)]
    [DataRow(StartupAction.Cancel), DataRow(StartupAction.End), DataRow(StartupAction.Dispose)]
    public void NavigationOrShutdownCancelsTheStartupWake(StartupAction action)
    {
        using var window = OpenWindow();
        var pending = CrossMachine(Connecting, settling: true);
        mux.Publish(pending);
        Kept(window.Refresh());
        switch (action)
        {
            case StartupAction.Space: window.EnterSpace(Remote, Work); break;
            case StartupAction.Tab: window.ChooseTab(Shell); break;
            case StartupAction.Pane: window.FocusPane(Left); break;
            case StartupAction.Cancel: window.CancelStartup(); break;
            case StartupAction.End: mux.Publish(MultiplexerSnapshot.Ended("Disconnected")); window.Refresh(); break;
            case StartupAction.Dispose: window.Dispose(); break;
        }
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(action == StartupAction.End ? 2 : 1, wakes);
        if (action is not (StartupAction.End or StartupAction.Dispose))
        {
            mux.Publish(CrossMachine(pending, settling: false));
            Kept(window.Refresh());
        }
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RemovalEvenBetweenRepaintsClearsSelectionAndForgetsTabAndPane(bool coalesced)
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        var removed = live.Next(default, [], [], [], []);
        mux.Publish(removed);
        if (!coalesced) Cleared(window.Refresh());
        var returned = WithSplit(removed);
        mux.Publish(returned);
        if (coalesced) Cleared(window.Refresh()); else Kept(window.Refresh());
        Assert.IsNull(window.Machine);
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Tab);
        Assert.IsNull(window.Focus);
        Selected(Prompt, window.EnterSpace(Remote, Work));
        Selected(Left, window.ChooseTab(Editor));
    }

    static MultiplexerSnapshot Drop(MultiplexerSnapshot live) => live.Next(live.Capabilities,
        [RemoteMachine with { State = MachineState.Unavailable, Spaces = [], OfflineGuidance = "Try again later" }], [], [], []);

    [TestMethod, DataRow(true), DataRow(false)]
    public void ReconnectRestoresTheSplitPaneAndRenewsAViewerAcrossACoalescedDrop(bool coalesced)
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        var offline = Drop(live);
        mux.Publish(offline);
        if (!coalesced)
        {
            Cleared(window.Refresh());
            Assert.AreEqual(Remote, window.Machine);
            Assert.IsNull(window.Space);
            Kept(window.Refresh());
        }
        var restored = WithSplit(offline);
        mux.Publish(restored);
        Selected(Right, window.Refresh(), renew: coalesced);
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(Editor, window.Tab);
        Kept(window.Refresh());
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false)]
    public void ReconnectWaitsForLayoutAndRestoresTheSpaceUnlessNavigationWins(bool browse, bool navigate)
    {
        using var window = OpenWindow(browse);
        var live = WithSplit(Connecting, new(Remote, Right, Exact: true));
        mux.Publish(live);
        window.Refresh();
        var offline = Drop(live);
        mux.Publish(offline);
        window.Refresh();
        var pending = offline.Next(default, [RemoteMachine with { Settling = true }, Local], BothMachines, [], []);
        mux.Publish(pending);
        Kept(window.Refresh());
        Assert.IsNull(window.Space);
        window.CancelStartup(); // Opening a card is not workspace navigation.
        if (navigate) window.EnterSpace(Home, Other);
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        Kept(window.Refresh());
        var settled = pending.Next(default, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        mux.Publish(settled);
        var entry = window.Refresh();
        if (navigate) Kept(entry);
        else if (browse) Cleared(entry);
        else Selected(Right, entry);
        Assert.AreEqual(navigate ? Home : Remote, window.Machine);
        Assert.AreEqual(navigate ? Other : Work, window.Space);
        Assert.AreEqual(navigate ? Map : browse ? null : Right, window.Focus);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(4, wakes);
    }

    [TestMethod, DataRow(true, true), DataRow(false, true), DataRow(true, false), DataRow(false, false)]
    public void TimeoutSkipsAnUnconfirmedEmptySpaceAndFollowsOnlyTheLiveFallback(bool fallback, bool pendingSpace)
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        var offline = Drop(live);
        var empty = Project with { Tabs = [], Settling = pendingSpace };
        var temporary = new SpaceSnapshot(Other, Remote, "Temporary", [Run with { SpaceId = Other }]);
        var remote = RemoteMachine with { Settling = !pendingSpace, Spaces = fallback ? [empty, temporary] : [empty] };
        var pending = offline.Next(default, [remote], fallback ? [new(Prompt, Remote, "")] : [], [], []);
        mux.Publish(offline);
        mux.Publish(pending);
        Cleared(window.Refresh()); // Clear the dead viewer immediately.
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        Kept(window.Refresh());
        Assert.AreEqual(3, wakes);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(4, wakes);
        if (fallback) Selected(Prompt, window.Refresh()); else Kept(window.Refresh());
        Assert.AreEqual(fallback ? Other : null, window.Space);
        Kept(window.Refresh());

        var settled = WithSplit(pending);
        mux.Publish(settled);
        if (fallback) Kept(window.Refresh()); else Selected(Right, window.Refresh());
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(fallback ? Prompt : Right, window.Focus);
        Assert.AreEqual(fallback ? Shell : Editor, window.Tab);
        Selected(window.Focus!.Value, window.EnterSpace(Remote, Work));
    }

    [TestMethod]
    public void ADisplayRenameKeepsTheViewerAndOnlyASurvivingSplitCanSupplyAReplacement()
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        var renamedTab = Split with { Title = "New label" };
        var renamedSpace = Project with { DisplayName = "Renamed", Tabs = [renamedTab, Run] };
        var renamed = live.Next(default, [RemoteMachine with { DisplayName = "New name", Spaces = [renamedSpace] }],
            live.Sessions.Values, [], []);
        mux.Publish(renamed);
        Kept(window.Refresh());
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(Right, window.Focus);
        Selected(Right, window.EnterSpace(Remote, Work));

        var sibling = renamed.Next(default, [RemoteMachine], [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        mux.Publish(sibling);
        Selected(Left, window.Refresh(), HandoffFocus.FromPane);
        var exited = sibling.Next(default, [RemoteMachine with { Spaces = [Project with { Tabs = [Run] }] }],
            [new(Prompt, Remote, "")], [], []);
        mux.Publish(exited);
        Kept(window.Refresh()); // A tab exit belongs to the two-signal handoff.
        Assert.IsNull(window.Tab);
        Assert.IsNull(window.Focus);
        var pruned = exited.Next(default, [RemoteMachine with { Spaces = [] }], [], [], []);
        mux.Publish(pruned);
        Assert.IsInstanceOfType<ViewerTransition.Release>(window.Refresh().Viewer);
        Assert.IsNull(window.Space);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void StartupUsesTheFirstOccupiedSpaceOrTheFirstConfirmedEmptyOne(bool occupied)
    {
        using var window = OpenWindow();
        var archive = new SpaceSnapshot(Other, Remote, "Archive", []);
        var project = occupied ? Project : Project with { Tabs = [] };
        var live = Connecting.Next(default, [RemoteMachine with { Spaces = [archive, project] }],
            occupied ? [new(Left, Remote, ""), new(Prompt, Remote, "")] : [], [], []);
        mux.Publish(live);
        if (occupied) Selected(Left, window.Refresh()); else Cleared(window.Refresh());
        Assert.AreEqual(occupied ? Work : Other, window.Space);
    }

    [TestMethod]
    public void ExactTimeoutUsesAnAlreadyPlacedPaneEvenWhenTheSavedLayoutIsLate()
    {
        using var window = OpenWindow();
        var pending = WithSplit(Connecting, new(Remote, Right, Exact: true, Settling: true));
        mux.Publish(pending);
        Kept(window.Refresh());
        clock.Advance(TimeSpan.FromSeconds(5));
        Selected(Right, window.Refresh());
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(Right, window.Focus);
    }

    [TestMethod]
    public void ARememberedPaneThatMovedToAnotherTabIsNotAValidPreference()
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        window.ChooseTab(Shell);
        var nested = new SplitNode(SplitDirection.Vertical, .5, new PaneNode(Map), new PaneNode(Left));
        var changed = Edit with { Layout = new SplitNode(SplitDirection.Horizontal, .5, nested, new PaneNode(Prompt)) };
        var moved = Project with { Tabs = [Run with { Layout = new PaneNode(Right) }, changed] };
        var next = live.Next(default, [RemoteMachine with { Spaces = [moved] }, Local with { Spaces = [] }],
            [.. BothMachines, new(Right, Remote, "")], [], []);
        mux.Publish(next);
        window.Refresh();
        Selected(Map, window.ChooseTab(Editor));
        Assert.AreEqual(Remote, window.Machine); // Space owner, not the pane’s execution machine.
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CoalescedExecutionMachineDropOrReplacementRenewsThePaneOnce(bool removed)
    {
        using var window = OpenWindow();
        var executor = Local with { Spaces = [] };
        var owner = RemoteMachine with { Spaces = [Project with { Tabs = [Edit] }] };
        var live = Connecting.Next(default, [executor, owner], [new(Left, Home, "")], [], []);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Left);
        var emptyOwner = owner with { Spaces = [] };
        var interrupted = live.Next(default, removed ? [emptyOwner] : [executor with { State = MachineState.Unavailable }, emptyOwner],
            [], [], []);
        var returned = interrupted.Next(default, live.Machines, live.Sessions.Values, [], []);
        mux.Publish(interrupted);
        mux.Publish(returned);
        Selected(Left, window.Refresh(), renew: true);
        Assert.AreEqual(Remote, window.Machine);
        Assert.AreEqual(Work, window.Space);
        Kept(window.Refresh());
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void AQueuedDeadlineCannotOpenALateOrStillUnsettledBackstageOrigin(bool settled)
    {
        using var window = OpenWindow();
        var pending = CrossMachine(Connecting, settling: true);
        mux.Publish(pending);
        Kept(window.Refresh());
        clock.Advance(TimeSpan.FromMilliseconds(5001));
        // The UI pulls only the latest snapshot, even if the deadline wake was first.
        var late = pending.Next(default, [RemoteMachine, Local with { Settling = !settled }],
            [.. BothMachines, new(Child, Remote, "")], [new(Child, Home, Other, Map)], [],
            launch: new(Remote, Child, Exact: true, Settling: !settled));
        mux.Publish(late);
        Cleared(window.Refresh(), new NoticeTransition.Show("The requested terminal is not live on this machine."));
        Assert.IsNull(window.Space);
        mux.Publish(CrossMachine(late, settling: false));
        Kept(window.Refresh());
    }

    static readonly MultiplexerCapabilities Writable = new(true, true, false);

    static MultiplexerSnapshot WritableWorkspace() => Connecting.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);

    [TestMethod]
    public void UnavailableTargetsNeverDispatchCommands()
    {
        using var window = OpenWindow();
        Kept(window.BeginCreateSpace(Remote));
        Kept(window.BeginCloseTab(Editor));
        Publish(Project);
        window.Refresh();
        mux.Publish(Drop(window.Snapshot));
        window.Refresh();
        Kept(window.BeginCreateSpace(Remote));
        Kept(window.BeginCreateTab(Work));
        Kept(window.BeginCloseTab(Editor));
        Assert.IsEmpty(mux.Requests);
        Assert.IsEmpty(mux.Closes);
    }

    [TestMethod, DataRow(true, false), DataRow(false, true), DataRow(false, false), DataRow(true, true)]
    public void CreationUsesTheTargetCapabilityAndOneWindowWideSlot(bool spaces, bool tabs)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(new(spaces, tabs, false), [RemoteMachine, Local], BothMachines, [], []);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Prompt);
        Assert.AreEqual(spaces, window.CanCreateSpace(Home));
        Assert.AreEqual(tabs, window.CanCreateTab(Work));
        Kept(window.BeginCreateTab(new("gone")));
        Assert.IsEmpty(mux.Requests);
        window.BeginCreateTab(Work);
        window.BeginCreateSpace(Home);
        Assert.AreEqual(spaces || tabs, window.IsCreating);
        Assert.AreEqual(spaces || tabs, window.AwaitingCreatedSelection);
        Assert.IsFalse(window.CanCreateSpace(Home));
        Assert.IsFalse(window.CanCreateTab(Work));
        if (!spaces && !tabs) { Assert.IsEmpty(mux.Requests); return; }
        var request = mux.Requests.Single();
        Assert.AreEqual(tabs ? null : Home, request.Machine);
        Assert.AreEqual(tabs ? Work : null, request.Space);
        Assert.AreEqual(Prompt, request.Hint);
        mux.Launch.SetResult(new CreateResult.Failed("Please retry."));
        Assert.AreEqual(2, wakes);
        Assert.IsTrue(window.IsCreating); // Only the window's next pull can unblock controls.
        Kept(window.Refresh(), new NoticeTransition.Show("Please retry."));
        Assert.IsFalse(window.IsCreating);
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.AreEqual(spaces, window.CanCreateSpace(Home));
        Assert.AreEqual(tabs, window.CanCreateTab(Work));
        Assert.AreEqual(Prompt, window.Focus);
    }

    static readonly SpaceId NewSpace = new("valley");
    static readonly TabId NewTab = new("not a session");
    static readonly TerminalSessionId First = new("stone"), Last = new("sand");

    static MultiplexerSnapshot Placed(MultiplexerSnapshot previous, bool newSpace)
    {
        var tab = new TabSnapshot(NewTab, newSpace ? NewSpace : Work, "New", "New",
            new SplitNode(SplitDirection.Vertical, .6, new PaneNode(First), new PaneNode(Last)));
        var remote = RemoteMachine with { Spaces = newSpace ? [Project, new(NewSpace, Remote, "New", [tab])]
            : [Project with { Tabs = [Edit, Run, tab] }] };
        return previous.Next(Writable, [remote, Local], [.. BothMachines, new(First, Remote, ""), new(Last, Remote, "")], [], []);
    }

    [TestMethod, DataRow(true, true), DataRow(true, false), DataRow(false, true), DataRow(false, false)]
    public void OnlyConfirmedPlacementEntersTheFirstSplitPaneAndOnlyNewSpacesExpand(bool newSpace, bool refreshBeforeConfirmation)
    {
        using var window = OpenWindow(browse: newSpace);
        var live = Connecting.Next(Writable, [RemoteMachine, Local], BothMachines, [], [], launch: new(Remote));
        mux.Publish(live);
        window.Refresh();
        if (newSpace) window.BeginCreateSpace(Remote); else window.BeginCreateTab(Work);
        Assert.IsTrue(window.IsCreating);
        window.CancelStartup(); // Peeking at the Backstage picker is not navigation.
        var placed = Placed(live, newSpace);
        mux.Publish(placed);
        if (refreshBeforeConfirmation) Kept(window.Refresh());
        Assert.AreSame(refreshBeforeConfirmation ? placed : live, window.Snapshot);
        Assert.AreEqual(newSpace ? null : Left, window.Focus);
        var space = newSpace ? NewSpace : Work;
        mux.Launch.SetResult(new CreateResult.Created(space, NewTab));
        Selected(First, window.Refresh(), expandMachine: newSpace ? Remote : null);
        Assert.AreEqual(NewTab, window.Tab);
        Assert.AreEqual(First, window.Focus);
        Assert.AreEqual(space, window.Space);
        Assert.IsFalse(window.IsCreating);
        Kept(window.Refresh());
    }

    const string Slow = "Still waiting for the new shell. Check the machine before trying again.";

    [TestMethod, DataRow(true), DataRow(false)]
    public void PatienceSurvivesAnEarlyWakeButNeverBeatsACompletedLaunch(bool settled)
    {
        using var window = new WorkspaceSelection(mux, new EarlyTimerClock(clock), () => wakes++, false);
        var empty = Connecting.Next(Writable, [RemoteMachine with { Spaces = [Project with { Tabs = [] }] }], [], [], []);
        mux.Publish(empty);
        window.Refresh();
        window.BeginCreateTab(Work);
        Assert.IsNull(mux.Requests.Single().Hint);
        clock.Advance(TimeSpan.FromMilliseconds(9999));
        Assert.AreEqual(2, wakes);
        Kept(window.Refresh());
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(3, wakes);
        if (!settled)
        {
            Kept(window.Refresh(), new NoticeTransition.Show(Slow));
            Assert.IsTrue(window.AwaitingCreatedSelection);
            clock.Advance(TimeSpan.FromSeconds(15));
            Assert.AreEqual(3, wakes);
            Kept(window.Refresh());
        }
        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Kept(window.Refresh(), new NoticeTransition.Show("Launch refused."));
        Kept(window.Refresh());
    }

    [TestMethod, DataRow("space"), DataRow("tab"), DataRow("same tab"), DataRow("same pane"), DataRow("agent"), DataRow("card")]
    public void NavigationDisarmsSelectionAndFeedbackButDoesNotReleaseTheLaunch(string destination)
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Left);
        window.BeginCreateTab(Work);
        window.FocusPane(new("missing"));
        window.ChooseTab(new("missing"));
        Assert.IsTrue(window.AwaitingCreatedSelection);
        switch (destination)
        {
            case "space": window.EnterSpace(Home, Other); break;
            case "tab": window.ChooseTab(Shell); break;
            case "same tab": window.ChooseTab(Editor); break;
            case "same pane": window.FocusPane(Left); break;
            case "agent": window.FocusPane(Map); break;
            case "card": Assert.AreEqual(new NoticeTransition.Keep(), window.EnterBackstage().Notice); break;
        }
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.IsTrue(window.IsCreating);
        Kept(window.BeginCreateSpace(Home));
        var focus = window.Focus;
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.AreEqual(1, wakes);
        Kept(window.Refresh());
        var placed = Placed(live, false);
        mux.Publish(placed);
        mux.Launch.SetResult(destination is "space" or "same pane" or "card" ? new CreateResult.Created(Work, NewTab)
            : new CreateResult.Failed("Late failure"));
        Kept(window.Refresh());
        Assert.AreEqual(focus, window.Focus);
        Assert.IsTrue(window.CanCreateTab(Work));
        Assert.HasCount(1, mux.Requests);
    }

    [TestMethod]
    public void OpeningACardClearsOnlyTheSlowNoticeAndDoesNotCancelReconnectRecovery()
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Prompt);
        window.BeginCreateSpace(Home);
        var offline = Drop(live);
        mux.Publish(offline);
        window.Refresh();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh().Notice);
        Assert.AreEqual(new NoticeTransition.Clear(Slow), window.EnterBackstage().Notice);
        Assert.AreEqual(new NoticeTransition.Keep(), window.EnterBackstage().Notice);
        mux.Publish(WithSplit(offline));
        Selected(Prompt, window.Refresh());
        Assert.IsTrue(window.IsCreating);
        Assert.IsFalse(window.AwaitingCreatedSelection);
    }

    [TestMethod]
    public void CreatedWithoutPublishedPlacementEndsCreationWithoutChangingSelection()
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Prompt);
        window.BeginCreateTab(Work);
        clock.Advance(TimeSpan.FromSeconds(10));
        Kept(window.Refresh(), new NoticeTransition.Show(Slow));

        // Deliberately violate the adapter contract: no placement preceded Created.
        mux.Launch.SetResult(new CreateResult.Created(Work, NewTab));
        Kept(window.Refresh(), new NoticeTransition.Clear(Slow));
        Assert.AreEqual(Shell, window.Tab);
        Assert.AreEqual(Prompt, window.Focus);
        Assert.IsFalse(window.IsCreating);
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.IsTrue(window.CanCreateTab(Work));

        mux.Publish(Placed(live, newSpace: false));
        Kept(window.Refresh());
    }

    public enum StalePlacement { Gone, Moved, OtherSpace, OtherMachine }

    [TestMethod, DataRow(StalePlacement.Gone), DataRow(StalePlacement.Moved)]
    [DataRow(StalePlacement.OtherSpace), DataRow(StalePlacement.OtherMachine)]
    public void AStaleOrMismatchedConfirmationOnlyClearsItsOwnSlowNotice(StalePlacement reason)
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Prompt);
        if (reason == StalePlacement.OtherMachine) window.BeginCreateSpace(Home);
        else window.BeginCreateTab(Work);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh().Notice);
        bool different = reason is StalePlacement.OtherSpace or StalePlacement.OtherMachine;
        var placed = Placed(live, different);
        mux.Publish(placed);
        if (reason == StalePlacement.Gone) mux.Publish(placed.Next(Writable, live.Machines, BothMachines, [], []));
        if (reason == StalePlacement.Moved) mux.Publish(Placed(placed, true));
        mux.Launch.SetResult(new CreateResult.Created(different ? NewSpace : Work, NewTab));
        Kept(window.Refresh(), new NoticeTransition.Clear(Slow));
        Assert.AreEqual(Prompt, window.Focus);
        Assert.IsFalse(window.IsCreating);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void EndedWinsOverPendingPatienceAndSettledErrors(bool failed)
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.BeginCreateTab(Other);
        clock.Advance(TimeSpan.FromSeconds(10));
        if (failed) mux.Launch.SetResult(new CreateResult.Failed("Too late"));
        var ended = MultiplexerSnapshot.Ended("Disconnected");
        mux.Publish(ended);
        Cleared(window.Refresh(), new NoticeTransition.Show("Disconnected", NoticeScope.Workspace));
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.IsFalse(window.IsCreating);
        Assert.IsNull(window.Focus);
        if (!failed) mux.Launch.SetResult(new CreateResult.Disconnected());
        Kept(window.Refresh());
    }

    [TestMethod]
    public void DisposalSilencesPendingCreationAndLayoutWakes()
    {
        var window = OpenWindow();
        var live = Connecting.Next(Writable, [RemoteMachine with { Settling = true }],
            [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        mux.Publish(live);
        window.Refresh();
        window.BeginCreateSpace(Remote);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.AreEqual(1, wakes); // Launch superseded startup.
        window.Dispose();
        clock.Advance(TimeSpan.FromSeconds(20));
        mux.Launch.SetResult(new CreateResult.Disconnected());
        Assert.AreEqual(1, wakes);
    }

    [TestMethod]
    public void SplitFallbackAndReconnectSettleIndependentlyOfCreation()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        window.BeginCreateSpace(Home);
        var sibling = live.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);
        mux.Publish(sibling);
        Selected(Left, window.Refresh(), HandoffFocus.FromPane);
        clock.Advance(TimeSpan.FromSeconds(7));
        var drop = sibling.Next(Writable, [RemoteMachine with { State = MachineState.Unavailable, Spaces = [] }, Local],
            [new(Map, Home, "")], [], []);
        var recovering = drop.Next(Writable, [RemoteMachine with { Settling = true }, Local], BothMachines, [], []);
        mux.Publish(drop);
        mux.Publish(recovering);
        Cleared(window.Refresh());
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.AreEqual(6, wakes);
        Selected(Left, window.Refresh(), notice: new NoticeTransition.Show(Slow));
        Assert.IsTrue(window.AwaitingCreatedSelection);
        var space = new SpaceSnapshot(NewSpace, Home, "New", [new(NewTab, NewSpace, "New", "New", new PaneNode(First))]);
        mux.Publish(recovering.Next(Writable, [RemoteMachine, Local with { Spaces = [.. Local.Spaces, space] }],
            [.. BothMachines, new(First, Home, "")], [], []));
        mux.Launch.SetResult(new CreateResult.Created(NewSpace, NewTab));
        Selected(First, window.Refresh(), expandMachine: Home);
    }

    [TestMethod]
    public void AlreadyCompletedCreationStillPostsOnePullWithoutAPatienceTimer()
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Launch.SetResult(new CreateResult.Failed("Unavailable"));
        mux.Publish(live);
        window.Refresh();
        window.BeginCreateTab(Other);
        Assert.AreEqual(2, wakes);
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.AreEqual(2, wakes);
        Assert.AreEqual(new NoticeTransition.Show("Unavailable"), window.Refresh().Notice);
    }

    [TestMethod]
    public void CompletionAndPlacementAreFoldedBeforeALaterMoveInTheSameRepaint()
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Prompt);
        window.BeginCreateTab(Work);
        var placed = Placed(live, false);
        mux.Publish(placed);
        mux.Launch.SetResult(new CreateResult.Created(Work, NewTab));
        mux.Publish(Placed(placed, true));
        Selected(First, window.Refresh());
        Assert.AreEqual(NewSpace, window.Space);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReconnectDoesNotSelectAnUnconfirmedFirstTabInAnEmptySpace(bool coalesced)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [RemoteMachine with { Spaces = [Project with { Tabs = [] }] }], [], [], []);
        mux.Publish(live);
        window.Refresh();
        window.BeginCreateTab(Work);
        var offline = Drop(live);
        mux.Publish(offline);
        if (!coalesced) window.Refresh();
        var returned = offline.Next(Writable, [RemoteMachine with { Spaces = [Project with { Tabs = [Run] }] }],
            [new(Prompt, Remote, "")], [], []);
        mux.Publish(returned);
        Cleared(window.Refresh());
        Assert.AreEqual(Work, window.Space);
        Assert.IsNull(window.Focus);
        Kept(window.Refresh());
        mux.Launch.SetResult(new CreateResult.Created(Work, Shell));
        Selected(Prompt, window.Refresh());
    }

    [TestMethod]
    public void AutomaticSplitFallbackAndReconnectKeepAnAlreadyVisibleLaunchNotice()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        window.BeginCreateSpace(Home);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh().Notice);
        var sibling = live.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);
        mux.Publish(sibling);
        Selected(Left, window.Refresh(), HandoffFocus.FromPane, notice: new NoticeTransition.Keep());
        var offline = Drop(sibling);
        mux.Publish(offline);
        mux.Publish(WithSplit(offline));
        Selected(Left, window.Refresh(), renew: true, notice: new NoticeTransition.Keep());
        Assert.AreEqual(new NoticeTransition.Clear(Slow), window.EnterBackstage().Notice);
    }

    [TestMethod]
    public void ReconnectCannotUseAnUnconfirmedNewSpaceAsFallbackForAPrunedOne()
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Left);
        window.BeginCreateSpace(Remote);
        var space = new SpaceSnapshot(NewSpace, Remote, "New", [new(NewTab, NewSpace, "New", "New", new PaneNode(First))]);
        var offline = Drop(live);
        mux.Publish(offline);
        var returned = offline.Next(Writable, [RemoteMachine with { Spaces = [space] }], [new(First, Remote, "")], [], []);
        mux.Publish(returned);
        Cleared(window.Refresh());
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Focus);
        mux.Launch.SetResult(new CreateResult.Created(NewSpace, NewTab));
        Selected(First, window.Refresh(), expandMachine: Remote);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RefocusingTheSamePaneClearsOnlyLaunchFeedback(bool viaTab)
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Left);
        WorkspaceTransition Refocus() => viaTab ? window.ChooseTab(Editor) : window.FocusPane(Left);

        // A close refusal or a pending kill belongs to the existing selection.
        Assert.AreEqual(new NoticeTransition.Keep(), Refocus().Notice);
        window.BeginCreateTab(Work);
        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Assert.AreEqual(new NoticeTransition.Show("Launch refused."), window.Refresh().Notice);
        Assert.AreEqual(new NoticeTransition.Clear("Launch refused."), Refocus().Notice);
        Assert.AreEqual(new NoticeTransition.Keep(), Refocus().Notice);

        mux.Launch = new();
        window.BeginCreateTab(Work);
        Assert.IsTrue(window.IsCreating);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh().Notice);
        Assert.AreEqual(new NoticeTransition.Clear(Slow), Refocus().Notice);
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.AreEqual(Left, window.Focus);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void FailureMatchingTheSlowNoticeDoesNotCountAsFeedbackForTheNextLaunch(bool openCard)
    {
        using var window = OpenWindow();
        var live = WritableWorkspace();
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Left);
        window.BeginCreateTab(Work);
        mux.Launch.SetResult(new CreateResult.Failed(WorkspaceSelection.CreationSlowNotice));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh().Notice);

        mux.Launch = new();
        window.BeginCreateTab(Work);
        Assert.IsTrue(window.IsCreating);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.AreEqual(new NoticeTransition.Keep(), window.Refresh().Notice);
        if (openCard) Assert.AreEqual(new NoticeTransition.Keep(), window.EnterBackstage().Notice);
        clock.Advance(TimeSpan.FromSeconds(1));
        NoticeTransition expected = openCard ? new NoticeTransition.Keep() : new NoticeTransition.Show(Slow);
        Assert.AreEqual(expected, window.Refresh().Notice);
        Assert.AreEqual(new NoticeTransition.Keep(), window.Refresh().Notice);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void SplitFallbackForgetsTheLaunchFailureItCleared(bool anotherLaunchPending)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        mux.Publish(live);
        window.Refresh();
        window.FocusPane(Right);
        window.BeginCreateTab(Work);
        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Assert.AreEqual(new NoticeTransition.Show("Launch refused."), window.Refresh().Notice);
        if (anotherLaunchPending)
        {
            mux.Launch = new();
            window.BeginCreateTab(Work);
            Assert.IsTrue(window.IsCreating);
        }

        var sibling = live.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);
        mux.Publish(sibling);
        Selected(Left, window.Refresh(), HandoffFocus.FromPane);
        Assert.AreEqual(new NoticeTransition.Keep(), window.FocusPane(Left).Notice);
    }

    // Timer granularity can differ from the timestamp clock used to check a deadline.
    sealed class EarlyTimerClock(FakeTimeProvider inner) : TimeProvider
    {
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override long GetTimestamp() => inner.GetTimestamp();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime - TimeSpan.FromMilliseconds(1), period);
    }

    [TestMethod]
    public void AnEarlyTimerWakeDoesNotStrandAnExactPaneWaitingOnAnOptionalLayout()
    {
        using var window = new WorkspaceSelection(mux, new EarlyTimerClock(clock), () => wakes++, false);
        var pending = WithSplit(Connecting, new(Remote, Right, Exact: true, Settling: true));
        mux.Publish(pending);
        Kept(window.Refresh());
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.AreEqual(2, wakes);
        Kept(window.Refresh());
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(3, wakes);
        Selected(Right, window.Refresh());
    }
}
