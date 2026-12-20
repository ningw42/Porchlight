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

    [TestMethod]
    public void TransitionsRequireLiveIdentitiesAndExplicitViewerAndNoticeDecisions()
    {
        Assert.Throws<ArgumentException>(() => new ViewerTransition.Select(default));
        Assert.Throws<ArgumentException>(() => new ViewerTransition.Select(Left, ExpandMachine: default(MachineId)));
        Assert.Throws<ArgumentException>(() => new NoticeTransition.Show(" "));
        Assert.Throws<ArgumentException>(() => new NoticeTransition.Clear(""));
        Assert.Throws<ArgumentNullException>(() => new WorkspaceTransition(null!, new NoticeTransition.Keep()));
        Assert.Throws<ArgumentNullException>(() => new WorkspaceTransition(new ViewerTransition.Clear(), null!));
        Assert.Throws<ArgumentException>(() => new WorkspaceTransition(new ViewerTransition.Clear(), new NoticeTransition.Clear(), default(TerminalSessionId)));
        Assert.Throws<ArgumentException>(() => new WorkspaceTransition(new ViewerTransition.Keep(), new NoticeTransition.Keep(), Child));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void DefaultLaunchPrefersLocalThenAdapterOrder(bool hasLocal)
    {
        using var window = OpenWindow();
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(Connecting));
        var snapshot = Connecting.Next(default, [RemoteMachine, Local with { IsLocal = hasLocal }], BothMachines, [], []);
        Assert.AreEqual(WorkspaceTransition.Select(hasLocal ? Map : Left), window.Refresh(snapshot));
        Assert.AreEqual(hasLocal ? Home : Remote, window.Machine);
        Assert.AreEqual(hasLocal ? Other : Work, window.Space);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(snapshot, window.Focus));
    }

    [TestMethod]
    public void DefaultLaunchWithNoMachinesDoesNotReportARequestedMachine()
    {
        using var window = OpenWindow();
        var empty = Connecting.Next(default, [], [], [], []);
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(empty));
        Assert.IsNull(window.Machine);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(empty));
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
        Assert.AreEqual(WorkspaceTransition.Select(Prompt), window.Refresh(live));
        Assert.AreEqual(WorkspaceTransition.Select(Left), window.ChooseTab(live, Editor));
        Assert.AreEqual(WorkspaceTransition.Select(Right), window.FocusPane(live, Right));
        Assert.AreEqual(WorkspaceTransition.Select(Prompt), window.ChooseTab(live, Shell));
        Assert.AreEqual(WorkspaceTransition.Select(Right), window.ChooseTab(live, Editor));
        window.EnterSpace(live, Remote);
        Assert.AreEqual(WorkspaceTransition.Select(Right), window.EnterSpace(live, Remote, Work));
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.ChooseTab(live, new("gone")));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.FocusPane(live, new("absent")));
        Assert.AreEqual(Right, window.Focus);
        Assert.AreEqual(WorkspaceTransition.Select(Prompt), second.EnterSpace(live, Remote, Work));
        Assert.AreEqual(WorkspaceTransition.Select(Left), second.ChooseTab(live, Editor));

        var closed = live.Next(default, [RemoteMachine with { Spaces = [Project with { Tabs = [Run, Edit] }] }],
            [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        Assert.AreEqual(WorkspaceTransition.Select(Left), window.EnterSpace(closed, Remote, Work));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void MachineAndExactLaunchRespectBrowseAndPlaceTheExactSplitPane(bool browse)
    {
        using var normal = OpenWindow(browse);
        var machine = Connecting.Next(default, [Local, RemoteMachine], BothMachines, [], [], launch: new(Remote));
        Assert.AreEqual(browse ? WorkspaceTransition.Clear() : WorkspaceTransition.Select(Left), normal.Refresh(machine));
        Assert.AreEqual(Remote, normal.Machine);
        Assert.AreEqual(Work, normal.Space);

        using var exact = OpenWindow(browse);
        var entry = exact.Refresh(WithSplit(Connecting, new(Remote, Right, Exact: true)));
        Assert.AreEqual(browse ? WorkspaceTransition.Clear() : WorkspaceTransition.Select(Right), entry);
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
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(offline));
        Assert.AreEqual(Remote, window.Machine);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(WithSplit(offline, launch)));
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
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Clear(), new NoticeTransition.Show(unknownMachine ? "The requested machine is not available."
            : "The requested terminal is not live on this machine.")), window.Refresh(missing));
        Assert.AreEqual(launch.Machine, window.Machine);
        Assert.IsNull(window.Space);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(0, wakes);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(WithSplit(missing)));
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
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        Assert.AreEqual(Remote, window.Machine);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        var live = CrossMachine(pending, settling: false);
        Assert.AreEqual(browse ? WorkspaceTransition.Clear() : new WorkspaceTransition(new ViewerTransition.Select(Map), new NoticeTransition.Clear(), Child), window.Refresh(live));
        Assert.AreEqual(Home, window.Machine);
        Assert.AreEqual(Other, window.Space);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(0, wakes);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(live, window.Focus));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void SettlingDeadlineWakesOnceWithoutRestartingOrRedirectingAnExactMiss(bool exact)
    {
        using var window = OpenWindow();
        var pending = exact ? CrossMachine(Connecting, settling: true) : Connecting.Next(default,
            [RemoteMachine with { Settling = true }], [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(exact ? 4999 : 2999));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        Assert.AreEqual(0, wakes);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(1, wakes);
        var expected = exact ? new WorkspaceTransition(new ViewerTransition.Clear(), new NoticeTransition.Show("The requested terminal is not live on this machine.")) : WorkspaceTransition.Select(Left);
        Assert.AreEqual(expected, window.Refresh(pending));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(CrossMachine(pending, settling: false), window.Focus));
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
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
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
            Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(CrossMachine(pending, settling: false), window.Focus));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RemovalEvenBetweenRepaintsClearsSelectionAndForgetsTabAndPane(bool coalesced)
    {
        using var window = OpenWindow();
        var live = WithSplit(Connecting);
        window.FocusPane(live, Right);
        var removed = live.Next(default, [], [], [], []);
        if (!coalesced) Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(removed, Right));
        var returned = WithSplit(removed);
        Assert.AreEqual(coalesced ? WorkspaceTransition.Clear() : WorkspaceTransition.Keep(), window.Refresh(returned, window.Focus));
        Assert.IsNull(window.Machine);
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Tab);
        Assert.IsNull(window.Focus);
        Assert.AreEqual(WorkspaceTransition.Select(Prompt), window.EnterSpace(returned, Remote, Work));
        Assert.AreEqual(WorkspaceTransition.Select(Left), window.ChooseTab(returned, Editor));
    }

    static MultiplexerSnapshot Drop(MultiplexerSnapshot live) => live.Next(live.Capabilities,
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
            Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(offline, Right));
            Assert.AreEqual(Remote, window.Machine);
            Assert.IsNull(window.Space);
            Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(offline));
        }
        var restored = WithSplit(offline);
        Assert.AreEqual(WorkspaceTransition.Select(Right, renew: coalesced), window.Refresh(restored, coalesced ? Right : null));
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(restored, Right));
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
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        Assert.IsNull(window.Space);
        window.CancelStartup(); // Opening a card is not workspace navigation.
        if (navigate) window.EnterSpace(pending, Home, Other);
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending, window.Focus));
        var settled = pending.Next(default, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        var entry = window.Refresh(settled, window.Focus);
        Assert.AreEqual(navigate ? WorkspaceTransition.Keep() : browse ? WorkspaceTransition.Clear() : WorkspaceTransition.Select(Right), entry);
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
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(pending, Right)); // Clear the dead viewer immediately.
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        Assert.AreEqual(0, wakes);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(1, wakes);
        Assert.AreEqual(fallback ? WorkspaceTransition.Select(Prompt) : WorkspaceTransition.Keep(), window.Refresh(pending));
        Assert.AreEqual(fallback ? Other : null, window.Space);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending, window.Focus));

        var settled = WithSplit(pending);
        Assert.AreEqual(fallback ? WorkspaceTransition.Keep() : WorkspaceTransition.Select(Right), window.Refresh(settled, window.Focus));
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(fallback ? Prompt : Right, window.Focus);
        Assert.AreEqual(fallback ? Shell : Editor, window.Tab);
        Assert.AreEqual(WorkspaceTransition.Select(window.Focus!.Value), window.EnterSpace(settled, Remote, Work));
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
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(renamed, Right));
        Assert.AreEqual(Editor, window.Tab);
        Assert.AreEqual(Right, window.Focus);
        Assert.AreEqual(WorkspaceTransition.Select(Right), window.EnterSpace(renamed, Remote, Work));

        var sibling = renamed.Next(default, [RemoteMachine], [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        Assert.AreEqual(WorkspaceTransition.Select(Left), window.Refresh(sibling, Right));
        var exited = sibling.Next(default, [RemoteMachine with { Spaces = [Project with { Tabs = [Run] }] }],
            [new(Prompt, Remote, "")], [], []);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(exited, Left)); // A tab exit belongs to the two-signal handoff.
        Assert.IsNull(window.Tab);
        Assert.IsNull(window.Focus);
        var pruned = exited.Next(default, [RemoteMachine with { Spaces = [] }], [], [], []);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pruned));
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
        Assert.AreEqual(occupied ? WorkspaceTransition.Select(Left) : WorkspaceTransition.Clear(), window.Refresh(live));
        Assert.AreEqual(occupied ? Work : Other, window.Space);
    }

    [TestMethod]
    public void ExactTimeoutUsesAnAlreadyPlacedPaneEvenWhenTheSavedLayoutIsLate()
    {
        using var window = OpenWindow();
        var pending = WithSplit(Connecting, new(Remote, Right, Exact: true, Settling: true));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.AreEqual(WorkspaceTransition.Select(Right), window.Refresh(pending));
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
        Assert.AreEqual(WorkspaceTransition.Select(Map), window.ChooseTab(next, Editor));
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
        Assert.AreEqual(WorkspaceTransition.Select(Left, renew: true), window.Refresh(returned, Left));
        Assert.AreEqual(Remote, window.Machine);
        Assert.AreEqual(Work, window.Space);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(returned, Left));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void AQueuedDeadlineCannotOpenALateOrStillUnsettledBackstageOrigin(bool settled)
    {
        using var window = OpenWindow();
        var pending = CrossMachine(Connecting, settling: true);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(5001));
        // The UI pulls only the latest snapshot, even if the deadline wake was first.
        var late = pending.Next(default, [RemoteMachine, Local with { Settling = !settled }],
            [.. BothMachines, new(Child, Remote, "")], [new(Child, Home, Other, Map)], [],
            launch: new(Remote, Child, Exact: true, Settling: !settled));
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Clear(), new NoticeTransition.Show("The requested terminal is not live on this machine.")), window.Refresh(late));
        Assert.IsNull(window.Space);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(CrossMachine(late, settling: false)));
    }

    sealed class FakeMultiplexer(MultiplexerSnapshot snapshot) : IMultiplexer
    {
        readonly SnapshotTimeline timeline = new(snapshot);
        public MultiplexerSnapshot CurrentSnapshot => timeline.Current;
        public SnapshotCursor OpenCursor() => timeline.OpenCursor();
        public Task<CloseResult> CloseTabAsync(TabId tabId) => throw new NotSupportedException();
        public event Action? SnapshotChanged;
        public readonly TaskCompletionSource<CreateResult> Launch = new();
        public readonly List<(MachineId? Machine, SpaceId? Space, TerminalSessionId? Hint)> Requests = [];

        public Task<CreateResult> CreateSpaceAsync(MachineId machineId, TerminalSessionId? sourceSessionId = null)
        {
            Requests.Add((machineId, null, sourceSessionId));
            return Launch.Task;
        }

        public Task<CreateResult> CreateTabAsync(SpaceId spaceId, TerminalSessionId? sourceSessionId = null)
        {
            Requests.Add((null, spaceId, sourceSessionId));
            return Launch.Task;
        }

        public void Publish(MultiplexerSnapshot next)
        {
            timeline.Publish(next);
            SnapshotChanged?.Invoke();
        }

        public ITerminalAttachment Attach(TerminalSessionId sessionId, TerminalSize initialSize, ITerminalOutput output) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    static readonly MultiplexerCapabilities Writable = new(true, true, false);

    static (MultiplexerSnapshot Live, FakeMultiplexer Mux) WritableWorkspace()
    {
        var live = Connecting.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);
        return (live, new(live));
    }

    [TestMethod, DataRow(true, false), DataRow(false, true), DataRow(false, false), DataRow(true, true)]
    public void CreationUsesTheTargetCapabilityAndOneWindowWideSlot(bool spaces, bool tabs)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(new(spaces, tabs, false), [RemoteMachine, Local], BothMachines, [], []);
        var mux = new FakeMultiplexer(live);
        window.FocusPane(live, Prompt);
        Assert.AreEqual(spaces, window.CanCreateSpace(live, Home));
        Assert.AreEqual(tabs, window.CanCreateTab(live, Work));
        Assert.IsFalse(window.BeginCreateSpace(mux, Drop(live), Remote));
        Assert.IsFalse(window.BeginCreateTab(mux, Drop(live), Work));
        Assert.IsFalse(window.BeginCreateTab(mux, live, new("gone")));
        Assert.IsFalse(window.BeginCreateSpace(mux, Connecting, Remote));
        Assert.IsEmpty(mux.Requests);
        long generation = window.NavigationGeneration;
        Assert.AreEqual(tabs, window.BeginCreateTab(mux, live, Work));
        Assert.AreEqual(spaces && !tabs, window.BeginCreateSpace(mux, live, Home));
        Assert.AreEqual(spaces || tabs, window.IsCreating);
        Assert.AreEqual(spaces || tabs, window.AwaitingCreatedSelection);
        Assert.IsFalse(window.CanCreateSpace(live, Home));
        Assert.IsFalse(window.CanCreateTab(live, Work));
        if (!spaces && !tabs) { Assert.IsEmpty(mux.Requests); return; }
        Assert.AreEqual(generation + 1, window.NavigationGeneration);
        var request = mux.Requests.Single();
        Assert.AreEqual(tabs ? null : Home, request.Machine);
        Assert.AreEqual(tabs ? Work : null, request.Space);
        Assert.AreEqual(Prompt, request.Hint);
        mux.Launch.SetResult(new CreateResult.Failed("Please retry."));
        Assert.AreEqual(1, wakes);
        Assert.IsTrue(window.IsCreating); // Only the window's next pull can unblock controls.
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Keep(), new NoticeTransition.Show("Please retry.")),
            window.Refresh(live, Prompt));
        Assert.IsFalse(window.IsCreating);
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.AreEqual(spaces, window.CanCreateSpace(live, Home));
        Assert.AreEqual(tabs, window.CanCreateTab(live, Work));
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
    public void OnlyConfirmedPlacementEntersTheFirstSplitPaneAndOnlyNewSpacesExpand(bool newSpace, bool snapshotFirst)
    {
        using var window = OpenWindow(browse: newSpace);
        var live = Connecting.Next(Writable, [RemoteMachine, Local], BothMachines, [], [], launch: new(Remote));
        var mux = new FakeMultiplexer(live);
        window.Refresh(live);
        Assert.IsTrue(newSpace ? window.BeginCreateSpace(mux, live, Remote) : window.BeginCreateTab(mux, live, Work));
        window.CancelStartup(); // Peeking at the Backstage picker is not navigation.
        var placed = Placed(live, newSpace);
        if (snapshotFirst)
        {
            mux.Publish(placed);
            Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(placed, window.Focus));
        }
        else
        {
            // Even an acknowledged launch cannot complete the task before placement.
            Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(live, window.Focus));
            mux.Publish(placed);
        }
        Assert.AreEqual(newSpace ? null : Left, window.Focus);
        var space = newSpace ? NewSpace : Work;
        mux.Launch.SetResult(new CreateResult.Created(space, NewTab));
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Select(First, ExpandMachine: newSpace ? Remote : null),
            new NoticeTransition.Clear()), window.Refresh(mux.CurrentSnapshot, window.Focus));
        Assert.AreEqual(NewTab, window.Tab);
        Assert.AreEqual(First, window.Focus);
        Assert.AreEqual(space, window.Space);
        Assert.IsFalse(window.IsCreating);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(placed, First));
    }

    const string Slow = "Still waiting for the new shell. Check the machine before trying again.";

    [TestMethod, DataRow(true), DataRow(false)]
    public void PatienceSurvivesAnEarlyWakeButNeverBeatsACompletedLaunch(bool settled)
    {
        using var window = new WorkspaceSelection(new EarlyTimerClock(clock), () => wakes++, false);
        var empty = Connecting.Next(Writable, [RemoteMachine with { Spaces = [Project with { Tabs = [] }] }], [], [], []);
        var mux = new FakeMultiplexer(empty);
        window.Refresh(empty);
        Assert.IsTrue(window.BeginCreateTab(mux, empty, Work));
        Assert.IsNull(mux.Requests.Single().Hint);
        clock.Advance(TimeSpan.FromMilliseconds(9999));
        Assert.AreEqual(1, wakes);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(empty));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(2, wakes);
        if (!settled)
        {
            Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Keep(), new NoticeTransition.Show(Slow)), window.Refresh(empty));
            Assert.IsTrue(window.AwaitingCreatedSelection);
            clock.Advance(TimeSpan.FromSeconds(15));
            Assert.AreEqual(2, wakes);
            Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(empty));
        }
        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Keep(), new NoticeTransition.Show("Launch refused.")),
            window.Refresh(empty));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(empty));
    }

    [TestMethod, DataRow("space"), DataRow("tab"), DataRow("same tab"), DataRow("same pane"), DataRow("agent"), DataRow("card")]
    public void NavigationDisarmsSelectionAndFeedbackButDoesNotReleaseTheLaunch(string destination)
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.FocusPane(live, Left);
        window.BeginCreateTab(mux, live, Work);
        long generation = window.NavigationGeneration;
        window.FocusPane(live, new("missing"));
        window.ChooseTab(live, new("missing"));
        Assert.IsTrue(window.AwaitingCreatedSelection);
        switch (destination)
        {
            case "space": window.EnterSpace(live, Home, Other); break;
            case "tab": window.ChooseTab(live, Shell); break;
            case "same tab": window.ChooseTab(live, Editor); break;
            case "same pane": window.FocusPane(live, Left); break;
            case "agent": window.FocusPane(live, Map); break;
            case "card": Assert.AreEqual(new NoticeTransition.Keep(), window.EnterBackstage()); break;
        }
        Assert.AreEqual(generation + 1, window.NavigationGeneration);
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.IsTrue(window.IsCreating);
        Assert.IsFalse(window.BeginCreateSpace(mux, live, Home));
        var focus = window.Focus;
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.AreEqual(0, wakes);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(live, focus));
        var placed = Placed(live, false);
        mux.Publish(placed);
        mux.Launch.SetResult(destination is "space" or "same pane" or "card" ? new CreateResult.Created(Work, NewTab)
            : new CreateResult.Failed("Late failure"));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(placed, focus));
        Assert.AreEqual(focus, window.Focus);
        Assert.IsTrue(window.CanCreateTab(placed, Work));
        Assert.HasCount(1, mux.Requests);
    }

    [TestMethod]
    public void OpeningACardClearsOnlyTheSlowNoticeAndDoesNotCancelReconnectRecovery()
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.FocusPane(live, Prompt);
        window.BeginCreateSpace(mux, live, Home);
        var offline = Drop(live);
        window.Refresh(offline, Prompt);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh(offline).Notice);
        Assert.AreEqual(new NoticeTransition.Clear(Slow), window.EnterBackstage());
        Assert.AreEqual(new NoticeTransition.Keep(), window.EnterBackstage());
        Assert.AreEqual(WorkspaceTransition.Select(Prompt), window.Refresh(WithSplit(offline)));
        Assert.IsTrue(window.IsCreating);
        Assert.IsFalse(window.AwaitingCreatedSelection);
    }

    public enum StalePlacement { Gone, Moved, OtherSpace, OtherMachine }

    [TestMethod, DataRow(StalePlacement.Gone), DataRow(StalePlacement.Moved)]
    [DataRow(StalePlacement.OtherSpace), DataRow(StalePlacement.OtherMachine)]
    public void AStaleOrMismatchedConfirmationOnlyClearsItsOwnSlowNotice(StalePlacement reason)
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.FocusPane(live, Prompt);
        if (reason == StalePlacement.OtherMachine) window.BeginCreateSpace(mux, live, Home);
        else window.BeginCreateTab(mux, live, Work);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh(live, Prompt).Notice);
        bool different = reason is StalePlacement.OtherSpace or StalePlacement.OtherMachine;
        var placed = Placed(live, different);
        mux.Publish(placed);
        mux.Launch.SetResult(new CreateResult.Created(different ? NewSpace : Work, NewTab));
        if (reason == StalePlacement.Gone) mux.Publish(placed.Next(Writable, live.Machines, BothMachines, [], []));
        if (reason == StalePlacement.Moved) mux.Publish(Placed(placed, true));
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Keep(), new NoticeTransition.Clear(Slow)),
            window.Refresh(mux.CurrentSnapshot, Prompt));
        Assert.AreEqual(Prompt, window.Focus);
        Assert.IsFalse(window.IsCreating);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void EndedWinsOverPendingPatienceAndSettledErrors(bool failed)
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.Refresh(live);
        window.BeginCreateTab(mux, live, Other);
        clock.Advance(TimeSpan.FromSeconds(10));
        if (failed) mux.Launch.SetResult(new CreateResult.Failed("Too late"));
        var ended = MultiplexerSnapshot.Ended("Disconnected");
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(ended, Map));
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.IsFalse(window.IsCreating);
        Assert.IsNull(window.Focus);
        if (!failed) mux.Launch.SetResult(new CreateResult.Disconnected());
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(ended));
    }

    [TestMethod]
    public void DisposalSilencesPendingCreationAndLayoutWakes()
    {
        var window = OpenWindow();
        var live = Connecting.Next(Writable, [RemoteMachine with { Settling = true }],
            [new(Left, Remote, ""), new(Prompt, Remote, "")], [], []);
        var mux = new FakeMultiplexer(live);
        window.Refresh(live);
        window.BeginCreateSpace(mux, live, Remote);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.AreEqual(0, wakes); // Launch superseded startup.
        window.Dispose();
        clock.Advance(TimeSpan.FromSeconds(20));
        mux.Launch.SetResult(new CreateResult.Disconnected());
        Assert.AreEqual(0, wakes);
    }

    [TestMethod]
    public void SplitFallbackAndReconnectSettleIndependentlyOfCreation()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        var mux = new FakeMultiplexer(live);
        window.FocusPane(live, Right);
        window.BeginCreateSpace(mux, live, Home);
        var generation = window.NavigationGeneration;
        var sibling = live.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);
        Assert.AreEqual(WorkspaceTransition.Select(Left), window.Refresh(sibling, Right));
        clock.Advance(TimeSpan.FromSeconds(7));
        var drop = sibling.Next(Writable, [RemoteMachine with { State = MachineState.Unavailable, Spaces = [] }, Local],
            [new(Map, Home, "")], [], []);
        var recovering = drop.Next(Writable, [RemoteMachine with { Settling = true }, Local], BothMachines, [], []);
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(recovering, Left));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.AreEqual(2, wakes);
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Select(Left), new NoticeTransition.Show(Slow)),
            window.Refresh(recovering));
        Assert.AreEqual(generation, window.NavigationGeneration);
        Assert.IsTrue(window.AwaitingCreatedSelection);
        var space = new SpaceSnapshot(NewSpace, Home, "New", [new(NewTab, NewSpace, "New", "New", new PaneNode(First))]);
        mux.Publish(recovering.Next(Writable, [RemoteMachine, Local with { Spaces = [.. Local.Spaces, space] }],
            [.. BothMachines, new(First, Home, "")], [], []));
        mux.Launch.SetResult(new CreateResult.Created(NewSpace, NewTab));
        Assert.AreEqual(WorkspaceTransition.Select(First, expandMachine: Home), window.Refresh(mux.CurrentSnapshot, Left));
    }

    [TestMethod]
    public void AlreadyCompletedCreationStillPostsOnePullWithoutAPatienceTimer()
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        mux.Launch.SetResult(new CreateResult.Failed("Unavailable"));
        window.Refresh(live);
        window.BeginCreateTab(mux, live, Other);
        Assert.AreEqual(1, wakes);
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.AreEqual(1, wakes);
        Assert.AreEqual(new NoticeTransition.Show("Unavailable"), window.Refresh(live, Map).Notice);
    }

    [TestMethod]
    public void CompletionOvertakingAPullWaitsForTheAlreadyQueuedPlacementRepaint()
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.FocusPane(live, Prompt);
        window.BeginCreateTab(mux, live, Work);
        var pulled = mux.CurrentSnapshot;
        // The worker publishes and completes between the window's pull and Refresh.
        mux.Publish(Placed(live, false));
        mux.Launch.SetResult(new CreateResult.Created(Work, NewTab));
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pulled, Prompt));
        Assert.IsTrue(window.AwaitingCreatedSelection);
        Assert.AreEqual(WorkspaceTransition.Select(First), window.Refresh(mux.CurrentSnapshot, Prompt));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void ReconnectDoesNotSelectAnUnconfirmedFirstTabInAnEmptySpace(bool coalesced)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [RemoteMachine with { Spaces = [Project with { Tabs = [] }] }], [], [], []);
        var mux = new FakeMultiplexer(live);
        window.Refresh(live);
        window.BeginCreateTab(mux, live, Work);
        var offline = Drop(live);
        if (!coalesced) window.Refresh(offline);
        var returned = offline.Next(Writable, [RemoteMachine with { Spaces = [Project with { Tabs = [Run] }] }],
            [new(Prompt, Remote, "")], [], []);
        mux.Publish(returned);
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(returned));
        Assert.AreEqual(Work, window.Space);
        Assert.IsNull(window.Focus);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(returned));
        mux.Launch.SetResult(new CreateResult.Created(Work, Shell));
        Assert.AreEqual(WorkspaceTransition.Select(Prompt), window.Refresh(returned));
    }

    [TestMethod]
    public void AutomaticSplitFallbackAndReconnectKeepAnAlreadyVisibleLaunchNotice()
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        var mux = new FakeMultiplexer(live);
        window.FocusPane(live, Right);
        window.BeginCreateSpace(mux, live, Home);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh(live, Right).Notice);
        var sibling = live.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Select(Left), new NoticeTransition.Keep()),
            window.Refresh(sibling, Right));
        var returned = WithSplit(Drop(sibling));
        Assert.AreEqual(new WorkspaceTransition(new ViewerTransition.Select(Left, Renew: true), new NoticeTransition.Keep()),
            window.Refresh(returned, Left));
        Assert.AreEqual(new NoticeTransition.Clear(Slow), window.EnterBackstage());
    }

    [TestMethod]
    public void ReconnectCannotUseAnUnconfirmedNewSpaceAsFallbackForAPrunedOne()
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.FocusPane(live, Left);
        window.BeginCreateSpace(mux, live, Remote);
        var space = new SpaceSnapshot(NewSpace, Remote, "New", [new(NewTab, NewSpace, "New", "New", new PaneNode(First))]);
        var returned = Drop(live).Next(Writable, [RemoteMachine with { Spaces = [space] }], [new(First, Remote, "")], [], []);
        mux.Publish(returned);
        Assert.AreEqual(WorkspaceTransition.Clear(), window.Refresh(returned, Left));
        Assert.IsNull(window.Space);
        Assert.IsNull(window.Focus);
        mux.Launch.SetResult(new CreateResult.Created(NewSpace, NewTab));
        Assert.AreEqual(WorkspaceTransition.Select(First, expandMachine: Remote), window.Refresh(returned));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void RefocusingTheSamePaneClearsOnlyLaunchFeedback(bool viaTab)
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.FocusPane(live, Left);
        WorkspaceTransition Refocus() => viaTab ? window.ChooseTab(live, Editor) : window.FocusPane(live, Left);

        // A close refusal or a pending kill belongs to the existing selection.
        Assert.AreEqual(new NoticeTransition.Keep(), Refocus().Notice);
        window.BeginCreateTab(mux, live, Work);
        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Assert.AreEqual(new NoticeTransition.Show("Launch refused."), window.Refresh(live, Left).Notice);
        Assert.AreEqual(new NoticeTransition.Clear("Launch refused."), Refocus().Notice);
        Assert.AreEqual(new NoticeTransition.Keep(), Refocus().Notice);

        window.BeginCreateTab(new FakeMultiplexer(live), live, Work);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh(live, Left).Notice);
        Assert.AreEqual(new NoticeTransition.Clear(Slow), Refocus().Notice);
        Assert.IsFalse(window.AwaitingCreatedSelection);
        Assert.AreEqual(Left, window.Focus);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public void FailureMatchingTheSlowNoticeDoesNotCountAsFeedbackForTheNextLaunch(bool openCard)
    {
        using var window = OpenWindow();
        var (live, mux) = WritableWorkspace();
        window.FocusPane(live, Left);
        window.BeginCreateTab(mux, live, Work);
        mux.Launch.SetResult(new CreateResult.Failed(WorkspaceSelection.CreationSlowNotice));
        Assert.AreEqual(new NoticeTransition.Show(Slow), window.Refresh(live, Left).Notice);

        Assert.IsTrue(window.BeginCreateTab(new FakeMultiplexer(live), live, Work));
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.AreEqual(new NoticeTransition.Keep(), window.Refresh(live, Left).Notice);
        if (openCard) Assert.AreEqual(new NoticeTransition.Keep(), window.EnterBackstage());
        clock.Advance(TimeSpan.FromSeconds(1));
        NoticeTransition expected = openCard ? new NoticeTransition.Keep() : new NoticeTransition.Show(Slow);
        Assert.AreEqual(expected, window.Refresh(live, Left).Notice);
        Assert.AreEqual(new NoticeTransition.Keep(), window.Refresh(live, Left).Notice);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public void SplitFallbackForgetsTheLaunchFailureItCleared(bool anotherLaunchPending)
    {
        using var window = OpenWindow();
        var live = Connecting.Next(Writable, [Tiled, Local], [.. BothMachines, new(Right, Remote, "")], [], []);
        var mux = new FakeMultiplexer(live);
        window.FocusPane(live, Right);
        window.BeginCreateTab(mux, live, Work);
        mux.Launch.SetResult(new CreateResult.Failed("Launch refused."));
        Assert.AreEqual(new NoticeTransition.Show("Launch refused."), window.Refresh(live, Right).Notice);
        if (anotherLaunchPending) Assert.IsTrue(window.BeginCreateTab(new FakeMultiplexer(live), live, Work));

        var sibling = live.Next(Writable, [RemoteMachine, Local], BothMachines, [], []);
        Assert.AreEqual(WorkspaceTransition.Select(Left), window.Refresh(sibling, Right));
        Assert.AreEqual(new NoticeTransition.Keep(), window.FocusPane(sibling, Left).Notice);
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
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.AreEqual(1, wakes);
        Assert.AreEqual(WorkspaceTransition.Keep(), window.Refresh(pending));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(2, wakes);
        Assert.AreEqual(WorkspaceTransition.Select(Right), window.Refresh(pending));
    }
}
