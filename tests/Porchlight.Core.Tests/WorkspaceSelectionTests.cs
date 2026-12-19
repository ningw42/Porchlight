using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public class WorkspaceSelectionTests
{
    readonly FakeTimeProvider clock = new();
    int wakes;
    WorkspaceSelection OpenWindow(bool browse = false) => new(clock, () => wakes++, browse);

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

    [TestMethod, DataRow(true), DataRow(false)]
    public void DefaultLaunchPrefersLocalThenAdapterOrder(bool hasLocal)
    {
        using var window = OpenWindow();
        Assert.IsNull(window.Refresh(Connecting));
        var snapshot = Connecting.Next(default, [RemoteMachine, Local with { IsLocal = hasLocal }], BothMachines, [], []);
        Assert.AreEqual(hasLocal ? Map : Left, window.Refresh(snapshot)?.Pane);
        Assert.AreEqual(hasLocal ? Home : Remote, window.Machine);
        Assert.AreEqual(hasLocal ? Other : Work, window.Space);
        Assert.IsNull(window.Refresh(snapshot, window.Focus));
    }

    [TestMethod]
    public void DefaultLaunchWithNoMachinesDoesNotReportARequestedMachine()
    {
        using var window = OpenWindow();
        var empty = Connecting.Next(default, [], [], [], []);
        Assert.AreEqual(new WorkspaceEntry(), window.Refresh(empty));
        Assert.IsNull(window.Machine);
        Assert.IsNull(window.Refresh(empty));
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
        Assert.AreEqual(Prompt, window.Refresh(live)?.Pane);
        Assert.AreEqual(Left, window.ChooseTab(live, Editor)?.Pane);
        Assert.AreEqual(Right, window.FocusPane(live, Right)?.Pane);
        Assert.AreEqual(Prompt, window.ChooseTab(live, Shell)?.Pane);
        Assert.AreEqual(Right, window.ChooseTab(live, Editor)?.Pane);
        window.EnterSpace(live, Remote);
        Assert.AreEqual(Right, window.EnterSpace(live, Remote, Work).Pane);
        Assert.AreEqual(Editor, window.Tab);
        Assert.IsNull(window.ChooseTab(live, new("gone")));
        Assert.IsNull(window.FocusPane(live, new("absent")));
        Assert.AreEqual(Right, window.Focus);
        Assert.AreEqual(Prompt, second.EnterSpace(live, Remote, Work).Pane);
        Assert.AreEqual(Left, second.ChooseTab(live, Editor)?.Pane);

        var closed = live.Next(default, [RemoteMachine with { Spaces = [Project with { Tabs = [Run, Edit] }] }],
            [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        Assert.AreEqual(Left, window.EnterSpace(closed, Remote, Work).Pane);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void MachineAndExactLaunchRespectBrowseAndPlaceTheExactSplitPane(bool browse)
    {
        using var normal = OpenWindow(browse);
        var machine = Connecting.Next(default, [Local, RemoteMachine], BothMachines, [], [], launch: new(Remote));
        Assert.AreEqual(browse ? null : Left, normal.Refresh(machine)?.Pane);
        Assert.AreEqual(Remote, normal.Machine);
        Assert.AreEqual(Work, normal.Space);

        using var exact = OpenWindow(browse);
        var entry = exact.Refresh(WithSplit(Connecting, new(Remote, Right, Exact: true)));
        Assert.AreEqual(new WorkspaceEntry(browse ? null : Right), entry);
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
        Assert.AreEqual(new WorkspaceEntry(), window.Refresh(offline));
        Assert.AreEqual(Remote, window.Machine);
        Assert.IsNull(window.Refresh(WithSplit(offline, launch)));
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
        Assert.AreEqual(new WorkspaceEntry(Notice: unknownMachine ? "The requested machine is not available."
            : "The requested terminal is not live on this machine."), window.Refresh(missing));
        Assert.AreEqual(launch.Machine, window.Machine);
        Assert.IsNull(window.Space);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(0, wakes);
        Assert.IsNull(window.Refresh(WithSplit(missing)));
        Assert.IsNull(window.Focus);
    }

    static MultiplexerSnapshot CrossMachine(MultiplexerSnapshot previous, bool settling) =>
        previous.Next(default, [RemoteMachine, Local with { Settling = settling }],
            settling ? BothMachines : [.. BothMachines, new(Child, Remote, "")],
            settling ? [] : [new(Child, Home, Other, Map)], [], launch: new(Remote, Child, Exact: true, Settling: settling));

    [TestMethod, DataRow(false), DataRow(true)]
    public void ExactBackstageWaitsForItsOriginThenEntersThatSpaceOnce(bool browse)
    {
        using var window = OpenWindow(browse);
        var pending = CrossMachine(Connecting, settling: true);
        Assert.IsNull(window.Refresh(pending));
        Assert.AreEqual(Remote, window.Machine);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.IsNull(window.Refresh(pending));
        var live = CrossMachine(pending, settling: false);
        Assert.AreEqual(new WorkspaceEntry(browse ? null : Map, browse ? null : Child), window.Refresh(live));
        Assert.AreEqual(Home, window.Machine);
        Assert.AreEqual(Other, window.Space);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(0, wakes);
        Assert.IsNull(window.Refresh(live, window.Focus));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void SettlingDeadlineWakesOnceWithoutRestartingOrRedirectingAnExactMiss(bool exact)
    {
        using var window = OpenWindow();
        var pending = exact ? CrossMachine(Connecting, settling: true) : Connecting.Next(default,
            [RemoteMachine with { Settling = true }], [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        Assert.IsNull(window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(exact ? 4999 : 2999));
        Assert.IsNull(window.Refresh(pending));
        Assert.AreEqual(0, wakes);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(1, wakes);
        var expected = exact ? new WorkspaceEntry(Notice: "The requested terminal is not live on this machine.") : new(Left);
        Assert.AreEqual(expected, window.Refresh(pending));
        Assert.IsNull(window.Refresh(CrossMachine(pending, settling: false), expected.Pane));
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(1, wakes);
    }

    public enum StartupAction { Space, Tab, Pane, Cancel, End, Dispose }

    [TestMethod]
    [DataRow(StartupAction.Space), DataRow(StartupAction.Tab), DataRow(StartupAction.Pane)]
    [DataRow(StartupAction.Cancel), DataRow(StartupAction.End), DataRow(StartupAction.Dispose)]
    public void NavigationOrShutdownCancelsTheStartupWake(StartupAction action)
    {
        using var window = OpenWindow();
        var pending = CrossMachine(Connecting, settling: true);
        Assert.IsNull(window.Refresh(pending));
        switch (action)
        {
            case StartupAction.Space: window.EnterSpace(pending, Remote, Work); break;
            case StartupAction.Tab: window.ChooseTab(pending, Shell); break;
            case StartupAction.Pane: window.FocusPane(pending, Left); break;
            case StartupAction.Cancel: window.CancelStartup(); break;
            case StartupAction.End: window.Refresh(MultiplexerSnapshot.Ended("Disconnected")); break;
            case StartupAction.Dispose: window.Dispose(); break;
        }
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(0, wakes);
        if (action is not (StartupAction.End or StartupAction.Dispose))
            Assert.IsNull(window.Refresh(CrossMachine(pending, settling: false), window.Focus));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RemovalEvenBetweenRepaintsClearsSelectionAndForgetsTabAndPane(bool coalesced)
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        window.FocusPane(live, Right);
        var removed = live.Next(default, [], [], [], []);
        if (!coalesced) Assert.AreEqual(new WorkspaceEntry(), window.Refresh(removed, Right));
        var returned = WithSplit(removed);
        Assert.AreEqual(coalesced ? new WorkspaceEntry() : null, window.Refresh(returned, window.Focus));
        Assert.IsNull(window.Machine);
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Tab);
        Assert.IsNull(window.Focus);
        Assert.AreEqual(Prompt, window.EnterSpace(returned, Remote, Work).Pane);
        Assert.AreEqual(Left, window.ChooseTab(returned, Editor)?.Pane);
    }

    static MultiplexerSnapshot Drop(MultiplexerSnapshot live) => live.Next(default,
        [RemoteMachine with { State = MachineState.Unavailable, Spaces = [], OfflineGuidance = "Try again later" }], [], [], []);

    [TestMethod, DataRow(true), DataRow(false)]
    public void ReconnectRestoresTheSplitPaneAndRenewsAViewerAcrossACoalescedDrop(bool coalesced)
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        window.FocusPane(live, Right);
        var offline = Drop(live);
        if (!coalesced)
        {
            Assert.AreEqual(new WorkspaceEntry(), window.Refresh(offline, Right));
            Assert.AreEqual(Remote, window.Machine);
            Assert.IsNull(window.Space);
            Assert.IsNull(window.Refresh(offline));
        }
        var restored = WithSplit(offline);
        Assert.AreEqual(new WorkspaceEntry(Right, Renew: coalesced), window.Refresh(restored, coalesced ? Right : null));
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(Editor, window.Tab);
        Assert.IsNull(window.Refresh(restored, Right));
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false)]
    public void ReconnectWaitsForLayoutAndRestoresTheSpaceUnlessNavigationWins(bool browse, bool navigate)
    {
        using var window = OpenWindow(browse);
        var live = WithSplit(Connecting, new(Remote, Right, Exact: true));
        window.Refresh(live);
        var offline = Drop(live);
        window.Refresh(offline, window.Focus);
        var pending = offline.Next(default, [RemoteMachine with { Settling = true }, Local], BothMachines, [], []);
        Assert.IsNull(window.Refresh(pending));
        Assert.IsNull(window.Space);
        window.CancelStartup(); // Opening a card is not workspace navigation.
        if (navigate) window.EnterSpace(pending, Home, Other);
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        Assert.IsNull(window.Refresh(pending, window.Focus));
        var settled = pending.Next(default, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        var entry = window.Refresh(settled, window.Focus);
        Assert.AreEqual(navigate ? null : new WorkspaceEntry(browse ? null : Right), entry);
        Assert.AreEqual(navigate ? Home : Remote, window.Machine);
        Assert.AreEqual(navigate ? Other : Work, window.Space);
        Assert.AreEqual(navigate ? Map : browse ? null : Right, window.Focus);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, wakes);
    }

    [TestMethod, DataRow(true, true), DataRow(false, true), DataRow(true, false), DataRow(false, false)]
    public void TimeoutSkipsAnUnconfirmedEmptySpaceAndFollowsOnlyTheLiveFallback(bool fallback, bool pendingSpace)
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        window.FocusPane(live, Right);
        var offline = Drop(live);
        var empty = Project with { Tabs = [], Settling = pendingSpace };
        var temporary = new SpaceSnapshot(Other, Remote, "Temporary", [Run with { SpaceId = Other }]);
        var remote = RemoteMachine with { Settling = !pendingSpace, Spaces = fallback ? [empty, temporary] : [empty] };
        var pending = offline.Next(default, [remote], fallback ? [new(Prompt, Remote, "")] : [], [], []);
        Assert.AreEqual(new WorkspaceEntry(), window.Refresh(pending, Right)); // Clear the dead viewer immediately.
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        Assert.IsNull(window.Refresh(pending));
        Assert.AreEqual(0, wakes);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(1, wakes);
        Assert.AreEqual(fallback ? new WorkspaceEntry(Prompt) : null, window.Refresh(pending));
        Assert.AreEqual(fallback ? Other : null, window.Space);
        Assert.IsNull(window.Refresh(pending, window.Focus));

        var settled = WithSplit(pending);
        Assert.AreEqual(fallback ? null : new WorkspaceEntry(Right), window.Refresh(settled, window.Focus));
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(fallback ? Prompt : Right, window.Focus);
        Assert.AreEqual(fallback ? Shell : Editor, window.Tab);
        Assert.AreEqual(window.Focus, window.EnterSpace(settled, Remote, Work).Pane);
    }

    [TestMethod]
    public void ADisplayRenameKeepsTheViewerAndOnlyASurvivingSplitCanSupplyAReplacement()
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        window.FocusPane(live, Right);
        var renamedTab = Split with { Title = "New label" };
        var renamedSpace = Project with { DisplayName = "Renamed", Tabs = [renamedTab, Run] };
        var renamed = live.Next(default, [RemoteMachine with { DisplayName = "New name", Spaces = [renamedSpace] }],
            live.Sessions.Values, [], []);
        Assert.IsNull(window.Refresh(renamed, Right));
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(Right, window.Focus);
        Assert.AreEqual(Right, window.EnterSpace(renamed, Remote, Work).Pane);

        var sibling = renamed.Next(default, [RemoteMachine], [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        Assert.AreEqual(new WorkspaceEntry(Left), window.Refresh(sibling, Right));
        var exited = sibling.Next(default, [RemoteMachine with { Spaces = [Project with { Tabs = [Run] }] }],
            [new(Prompt, Remote, "")], [], []);
        Assert.IsNull(window.Refresh(exited, Left)); // A tab exit belongs to the two-signal handoff.
        Assert.IsNull(window.Tab);
        Assert.IsNull(window.Focus);
        var pruned = exited.Next(default, [RemoteMachine with { Spaces = [] }], [], [], []);
        Assert.IsNull(window.Refresh(pruned));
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
        Assert.AreEqual(new WorkspaceEntry(occupied ? Left : null), window.Refresh(live));
        Assert.AreEqual(occupied ? Work : Other, window.Space);
    }

    [TestMethod]
    public void ExactTimeoutUsesAnAlreadyPlacedPaneEvenWhenTheSavedLayoutIsLate()
    {
        using var window = OpenWindow();
        var pending = WithSplit(Connecting, new(Remote, Right, Exact: true, Settling: true));
        Assert.IsNull(window.Refresh(pending));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.AreEqual(new WorkspaceEntry(Right), window.Refresh(pending));
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(Right, window.Focus);
    }

    [TestMethod]
    public void ARememberedPaneThatMovedToAnotherTabIsNotAValidPreference()
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        window.FocusPane(live, Right);
        window.ChooseTab(live, Shell);
        var nested = new SplitNode(SplitDirection.Vertical, .5, new PaneNode(Map), new PaneNode(Left));
        var changed = Edit with { Layout = new SplitNode(SplitDirection.Horizontal, .5, nested, new PaneNode(Prompt)) };
        var moved = Project with { Tabs = [Run with { Layout = new PaneNode(Right) }, changed] };
        var next = live.Next(default, [RemoteMachine with { Spaces = [moved] }, Local with { Spaces = [] }],
            [.. BothMachines, new(Right, Remote, "")], [], []);
        Assert.AreEqual(Map, window.ChooseTab(next, Editor)?.Pane);
        Assert.AreEqual(Remote, window.Machine); // Space owner, not the pane’s execution machine.
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void CoalescedExecutionMachineDropOrReplacementRenewsThePaneOnce(bool removed)
    {
        using var window = OpenWindow();
        var executor = Local with { Spaces = [] };
        var owner = RemoteMachine with { Spaces = [Project with { Tabs = [Edit] }] };
        var live = Connecting.Next(default, [executor, owner], [new(Left, Home, "")], [], []);
        window.FocusPane(live, Left);
        var emptyOwner = owner with { Spaces = [] };
        var interrupted = live.Next(default, removed ? [emptyOwner] : [executor with { State = MachineState.Unavailable }, emptyOwner],
            [], [], []);
        var returned = interrupted.Next(default, live.Machines, live.Sessions.Values, [], []);
        Assert.AreEqual(new WorkspaceEntry(Left, Renew: true), window.Refresh(returned, Left));
        Assert.AreEqual(Remote, window.Machine);
        Assert.AreEqual(Work, window.Space);
        Assert.IsNull(window.Refresh(returned, Left));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void AQueuedDeadlineCannotOpenALateOrStillUnsettledBackstageOrigin(bool settled)
    {
        using var window = OpenWindow();
        var pending = CrossMachine(Connecting, settling: true);
        Assert.IsNull(window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(5001));
        // The UI pulls only the latest snapshot, even if the deadline wake was first.
        var late = pending.Next(default, [RemoteMachine, Local with { Settling = !settled }],
            [.. BothMachines, new(Child, Remote, "")], [new(Child, Home, Other, Map)], [],
            launch: new(Remote, Child, Exact: true, Settling: !settled));
        Assert.AreEqual(new WorkspaceEntry(Notice: "The requested terminal is not live on this machine."), window.Refresh(late));
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Refresh(CrossMachine(late, settling: false)));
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
        using var window = new WorkspaceSelection(new EarlyTimerClock(clock), () => wakes++, false);
        var pending = WithSplit(Connecting, new(Remote, Right, Exact: true, Settling: true));
        Assert.IsNull(window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.AreEqual(1, wakes);
        Assert.IsNull(window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(2, wakes);
        Assert.AreEqual(Right, window.Refresh(pending)?.Pane);
    }
}
