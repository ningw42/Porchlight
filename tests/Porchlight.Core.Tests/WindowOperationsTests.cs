using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public partial class WindowOperationsTests
{
    static WindowShortcuts Map(WindowOperations operations, Action<WindowOperations> invoke)
    {
        var catalog = new ShortcutAction.Catalog();
        catalog.Define("test_action", KeyChord.Parse("Ctrl+B"), RepeatPolicy.SuppressRepeat, invoke);
        return new(operations, ShortcutMap.Resolve(new(catalog.All)));
    }

    static void Press(WindowShortcuts shortcuts) =>
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(new('B', RawKeyModifiers.LeftControl, false)));

    [TestMethod]
    public void SidebarVisibilityChangesOncePerStateWithoutChangingModeOrLosingFocus()
    {
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations();
        var hide = Map(operations, static window => window.SetSidebarOpen(false));
        var show = Map(operations, static window => window.SetSidebarOpen(true));

        operations.SetSidebarOpen(false);
        Press(hide);
        operations.SelectSidebarMode(SidebarMode.Agents);
        Assert.IsFalse(ui.IsSidebarOpen);
        Press(show);
        operations.SetSidebarOpen(true);
        Assert.AreEqual(SidebarMode.Agents, ui.CurrentSidebarMode);
        Assert.IsTrue(ui.IsSidebarOpen);
        CollectionAssert.AreEqual(new[] { "capture", "hide", "restore", "capture", "Agents", "restore",
            "capture", "show", "restore" }, ui.Events);

        ui.Events.Clear();
        Press(hide);
        operations.SetSidebarOpen(true);
        ui.IsClosing = true;
        Press(hide);
        CollectionAssert.AreEqual(new[] { "capture", "hide", "restore", "capture", "show", "restore" }, ui.Events);
    }

    [TestMethod]
    public void SidebarRenderCannotReplayAnEarlyToggleAndRestoresFocusEvenOnFailure()
    {
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations();
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            operations.SetSidebarOpen(false);
            throw new InvalidOperationException("Render failed");
        };

        Assert.ThrowsExactly<InvalidOperationException>(() => operations.SetSidebarOpen(false));
        Assert.IsTrue(ui.IsSidebarOpen);
        operations.SetSidebarOpen(false);
        CollectionAssert.AreEqual(new[] { "capture", "restore", "capture", "hide", "restore" }, ui.Events);
    }

    static readonly MachineId Home = new("local/7"), Remote = new("other:9");
    static readonly SpaceId Work = new("forest");
    static readonly TabId Editor = new("cedar:17");
    static readonly TerminalSessionId WorkSession = new("river");
    static readonly MachineSnapshot Local = new(Home, "Desk", true, MachineState.Connected, "", null,
        [new(Work, Home, "Work", [new(Editor, Work, "Edit", "Edit", new PaneNode(WorkSession))])]);
    static readonly MachineSnapshot Empty = new(Remote, "Lab", false, MachineState.Connected, "", null, []);

    static FakeMultiplexer Catalog(params AgentSnapshot[] agents) => new(MultiplexerSnapshot.Connecting(0)
        .Next(default, [Local, Empty], [new(WorkSession, Home, "")], [], agents));

    [TestMethod]
    public void MachineDisclosureTargetsOnlyTheRequestedGroupEvenWithTheSidebarHidden()
    {
        var mux = Catalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI { Machines = { [Home] = true, [Remote] = true } };
        var operations = ui.CreateOperations(selection);
        var collapse = Map(operations, static window => window.SetMachineGroupExpanded(Remote, false));
        operations.SetSidebarOpen(false);
        ui.Events.Clear();
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            operations.SetMachineGroupExpanded(Remote, false);
        };

        Press(collapse);
        operations.SetMachineGroupExpanded(Remote, false);
        operations.SetMachineGroupExpanded(Remote, true);
        Press(collapse);
        operations.SetMachineGroupExpanded(Home, false);
        Assert.IsFalse(ui.Machines[Home]);
        Assert.IsFalse(ui.Machines[Remote]);
        Assert.IsFalse(ui.IsSidebarOpen);
        Assert.AreEqual(Work, selection.Space);
        Assert.IsEmpty(mux.Requests);

        // A late request for the vanished machine must not affect the selected one, even during repaint.
        mux.Publish(selection.Snapshot.Next(default, [Local], [new(WorkSession, Home, "")], [], []));
        selection.Refresh();
        operations.SetMachineGroupExpanded(Remote, true);
        ui.IsClosing = true;
        operations.SetMachineGroupExpanded(Home, true);
        CollectionAssert.AreEqual(new[] { "other:9 False", "other:9 True", "other:9 False", "local/7 False" }, ui.Events);
    }

    [TestMethod]
    public void AgentDisclosureIgnoresRenderFeedbackOnlyInTheInvokingWindow()
    {
        var agent = new AgentSnapshot(WorkSession, new("Pi", "pi"), AgentStatus.Working);
        var mux = Catalog(agent);
        var snapshot = mux.CurrentSnapshot;
        using var leftSelection = OpenSelection(mux);
        using var rightSelection = OpenSelection(mux);
        var left = new RecordingWindowUI();
        var right = new RecordingWindowUI();
        var leftRoster = new AgentRoster();
        var rightRoster = new AgentRoster();
        var first = left.CreateOperations(leftSelection, leftRoster);
        var second = right.CreateOperations(rightSelection, rightRoster);
        var collapse = Map(second, static window => window.SetAgentGroupExpanded(AgentStatus.Working, false));
        first.SetSidebarOpen(false);
        second.SetSidebarOpen(false);
        left.Events.Clear();
        right.Events.Clear();

        left.Rendering = () =>
        {
            left.Rendering = null;
            // A conflicting callback tests re-entry, not just same-state idempotence.
            first.SetAgentGroupExpanded(AgentStatus.Working, true);
            Press(collapse);
        };
        first.SetAgentGroupExpanded(AgentStatus.Working, false);
        CollectionAssert.AreEqual(new[] { "Working False" }, left.Events);
        CollectionAssert.AreEqual(left.Events, right.Events);

        first.SetAgentGroupExpanded(AgentStatus.Working, true);
        Assert.IsTrue(leftRoster.Project(snapshot.Agents).Single().IsExpanded);
        Assert.IsFalse(rightRoster.Project(snapshot.Agents).Single().IsExpanded);
        Assert.IsFalse(left.IsSidebarOpen);
        Assert.IsFalse(right.IsSidebarOpen);
    }

    [TestMethod]
    public void AgentDisclosureFollowsStatusAcrossEmptyGroups()
    {
        var agent = new AgentSnapshot(WorkSession, new("Pi", "pi"), AgentStatus.Working);
        var mux = Catalog(agent);
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var roster = new AgentRoster();
        var operations = ui.CreateOperations(selection, roster);
        var collapse = Map(operations, static window => window.SetAgentGroupExpanded(AgentStatus.Working, false));
        var expand = Map(operations, static window => window.SetAgentGroupExpanded(AgentStatus.Working, true));

        bool IsExpanded() => roster.Project(selection.Snapshot.Agents).Single().IsExpanded;

        operations.SetAgentGroupExpanded(AgentStatus.Working, false);
        Press(collapse);
        Assert.IsFalse(IsExpanded());

        MoveTo(AgentStatus.Idle);
        Press(expand);
        Assert.IsTrue(IsExpanded());
        MoveTo(AgentStatus.Working);
        Assert.IsFalse(IsExpanded());
        Press(expand);
        operations.SetAgentGroupExpanded(AgentStatus.Working, true);
        ui.IsClosing = true;
        Press(collapse);
        Assert.IsTrue(IsExpanded());
        CollectionAssert.AreEqual(new[] { "Working False", "Working True" }, ui.Events);
        Assert.AreEqual(Work, selection.Space);
        Assert.AreEqual(SidebarMode.Spaces, ui.CurrentSidebarMode);

        void MoveTo(AgentStatus status)
        {
            mux.Publish(selection.Snapshot.Next(default, [Local], [new(WorkSession, Home, "")], [], [agent with { Status = status }]));
            selection.Refresh();
        }
    }

    [TestMethod]
    public void DisconnectDropsDisclosureTargetsButLeavesSidebarVisibilityAvailable()
    {
        var agent = new AgentSnapshot(WorkSession, new("Pi", "pi"), AgentStatus.Working);
        var mux = Catalog(agent);
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI { Machines = { [Home] = true }, TerminalFocused = false };
        var roster = new AgentRoster();
        var operations = ui.CreateOperations(selection, roster);
        var collapse = Map(operations, static window => window.SetAgentGroupExpanded(AgentStatus.Working, false));

        mux.Publish(MultiplexerSnapshot.Ended("Disconnected"));
        selection.Refresh();
        selection.Dispose();
        Press(collapse);
        operations.SetMachineGroupExpanded(Home, false);
        operations.SetSidebarOpen(false);

        Assert.IsTrue(roster.Project([agent]).Single().IsExpanded);
        CollectionAssert.AreEqual(new[] { "hide" }, ui.Events);
    }

    [TestMethod]
    public void ClosingAfterCheckingAvailabilityPreventsSidebarChanges()
    {
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations();
        Assert.IsTrue(operations.CanSelectSidebarMode);
        Assert.IsTrue(operations.CanSetSidebarOpen);
        ui.IsClosing = true;
        operations.SelectSidebarMode(SidebarMode.Agents);
        operations.SetSidebarOpen(false);

        Assert.IsFalse(operations.CanSelectSidebarMode);
        Assert.IsFalse(operations.CanSetSidebarOpen);
        Assert.IsTrue(ui.IsSidebarOpen);
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod]
    public void SelectionDuringRenderDoesNotReplayAndFailedRenderStillRestoresFocus()
    {
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations();
        ui.Rendering = () =>
        {
            ui.Rendering = null;
            operations.SelectSidebarMode(SidebarMode.Agents);
            throw new InvalidOperationException("Render failed");
        };

        Assert.ThrowsExactly<InvalidOperationException>(() => operations.SelectSidebarMode(SidebarMode.Agents));
        Assert.AreEqual(SidebarMode.Spaces, ui.CurrentSidebarMode);
        operations.SelectSidebarMode(SidebarMode.Agents);
        CollectionAssert.AreEqual(new[] { "capture", "restore", "capture", "Agents", "restore" }, ui.Events);
    }

    [TestMethod]
    public void SelectingTheSameModeAgainLeavesTheTerminalAlone()
    {
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations();

        operations.SelectSidebarMode(SidebarMode.Agents);
        operations.SelectSidebarMode(SidebarMode.Agents);

        Assert.AreEqual(SidebarMode.Agents, ui.CurrentSidebarMode);
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore" }, ui.Events);
    }
}

sealed class RecordingWindowUI : WindowUI
{
    public List<string> Events { get; } = [];
    public bool IsClosing { get; set; }
    public bool SettingsReady { get; set; } = true;
    public void ActivateSettings() => Events.Add("settings");
    public NoticeTransition.Show? WindowNotice { get; set; }
    NoticeTransition.Show? displayedNotice;
    public bool PaneStatusVisible { get; private set; }
    public PaneStatus? VisiblePaneStatus => PaneStatusVisible ? new(displayedNotice, WindowNotice) : null;

    public void ShowStatus(NoticeTransition.Show? source, bool inPane = true)
    {
        displayedNotice = WindowNotice = source;
        PaneStatusVisible = inPane;
    }

    public void ClearPaneStatus(bool clearNotice)
    {
        if (clearNotice) WindowNotice = null;
        displayedNotice = null;
        PaneStatusVisible = false;
        Events.Add("clear pane status");
    }

    public List<WindowTransition> Changes { get; } = [];
    public object? Card { get; set; }
    public BackstagePickerRequest? OpenPicker { get; set; }
    public BackstageCardState? CurrentCard { get; set; }

    public void ShowBackstageCard(BackstageCardState card, bool reuseView)
    {
        if (!reuseView) Card = new();
        CurrentCard = card;
        Events.Add($"{(reuseView ? "refocus" : "cover")} {card.Session.Id.Value}");
    }

    public void CloseBackstagePicker() => OpenPicker = null;

    public void ShowBackstagePicker(BackstagePickerRequest request)
    {
        Rendering?.Invoke();
        OpenPicker = request;
        Events.Add("picker");
    }

    public Action? Deferred { get; private set; }
    bool stale;
    public void ShowSessionUnavailable(bool visible)
    {
        if (visible != stale) Events.Add(visible ? WindowOperations.StaleSessionNotice : "clear stale");
        stale = visible;
    }
    public bool IsActive { get; set; } = true;
    public TerminalSessionId? ReadyPane { get; set; }
    public void BringToForeground() => Events.Add("foreground");
    public void FocusPane(TerminalSessionId session) => Events.Add($"focus {session.Value}");

    public WindowOperations CreateOperations(WindowSelection? selection = null, AgentRoster? roster = null,
        NotificationCenter? notifications = null) => new(this, roster ?? new(), () => selection, () => notifications);

    public void AfterInput(Action action)
    {
        Deferred = action;
        Events.Add("defer");
    }

    public void Apply(WindowTransition change)
    {
        Rendering?.Invoke();
        CurrentCard = CurrentCard?.Refresh(change.Snapshot);
        Changes.Add(change);
        Events.Add("apply");
    }

    public Func<bool, bool>? CaptureCardDismissal()
    {
        var card = Card;
        return card == null ? null : restoreFocus =>
        {
            if (IsClosing || Card != card) return false;
            if (OpenPicker?.SwitchFrom != null) CloseBackstagePicker();
            Card = null;
            CurrentCard = null;
            Events.Add("dismiss");
            if (restoreFocus && ReadyPane is { } pane) FocusPane(pane);
            return true;
        };
    }

    public Dictionary<MachineId, bool> Machines { get; } = [];
    public bool? MachineGroupExpanded(MachineId id) => Machines.TryGetValue(id, out var expanded) ? expanded : null;

    public void ShowMachineGroup(MachineId id, bool expanded)
    {
        Rendering?.Invoke();
        Machines[id] = expanded;
        Events.Add($"{id.Value} {expanded}");
    }

    public void ShowAgentGroup(AgentStatus status, bool expanded)
    {
        Rendering?.Invoke();
        Events.Add($"{status} {expanded}");
    }

    public SidebarMode CurrentSidebarMode { get; private set; } = SidebarMode.Spaces;
    public bool IsSidebarOpen { get; private set; } = true;
    public bool TerminalFocused { get; init; } = true;
    public Action? Rendering { get; set; }

    public Action? CapturingCloseFocus { get; set; }

    public void CaptureCloseFocus()
    {
        CapturingCloseFocus?.Invoke();
        Events.Add("close focus");
    }

    public Action? CaptureTerminalFocus()
    {
        if (!TerminalFocused) return null;
        Events.Add("capture");
        return () => Events.Add("restore");
    }

    public void ShowSidebar(bool open)
    {
        Rendering?.Invoke();
        IsSidebarOpen = open;
        Events.Add(open ? "show" : "hide");
    }

    public void ShowSidebarMode(SidebarMode mode)
    {
        Rendering?.Invoke();
        CurrentSidebarMode = mode;
        Events.Add(mode.ToString());
    }
}
