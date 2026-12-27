using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum SidebarMode { Spaces, Agents }
public readonly record struct SpaceTarget(MachineId Machine, SpaceId Space);
public readonly record struct TabTarget(MachineId Machine, SpaceId Space, TabId Tab);

// Guidance and Backstage failures can cover a retained notice without coming from it.
public readonly record struct PaneStatusNotice(NoticeTransition.Show? Source, NoticeTransition.Show? Retained)
{
    public bool ShowsRetainedNotice => Source != null && ReferenceEquals(Source, Retained);
}

public interface WindowUI
{
    bool IsClosing { get; }
    bool SettingsReady { get; }
    void ActivateSettings();
    PaneStatusNotice? VisiblePaneStatus { get; }
    void ClearPaneStatus(bool clearNotice);
    void Apply(WindowTransition change);
    void ShowSessionUnavailable(bool visible);
    void BringToForeground();
    bool IsActive { get; }
    TerminalSessionId? ReadyPane { get; }
    void FocusPane(TerminalSessionId session);
    // Remember native focus so a delayed close handoff can detect intervening user focus changes.
    void CaptureCloseFocus();
    // Keep the originating request available through the flyout’s committed choice.
    BackstagePickerRequest? OpenPicker { get; }
    void ShowBackstagePicker(BackstagePickerRequest request);
    void CloseBackstagePicker();
    BackstageCardState? CurrentCard { get; }
    void ShowBackstageCard(BackstageCardState card, bool reuseView);
    // Null when uncovered. Given whether to restore focus, dismiss only the captured card and its switcher.
    Func<bool, bool>? CaptureCardDismissal();
    // Queue once on this window after the current input finishes dispatching; never run inline.
    void AfterInput(Action action);
    bool? MachineGroupExpanded(MachineId id);
    void ShowMachineGroup(MachineId id, bool expanded);
    void ShowAgentGroup(AgentStatus status, bool expanded);
    bool IsSidebarOpen { get; }
    void ShowSidebar(bool open);
    SidebarMode CurrentSidebarMode { get; }
    void ShowSidebarMode(SidebarMode mode);
    // Return a restore action for the same still-mounted view, or null for non-terminal focus.
    Action? CaptureTerminalFocus();
}

public sealed partial class WindowOperations(WindowUI ui, AgentRoster roster, Func<WindowSelection?> getSelection,
    Func<NotificationCenter?> getNotifications)
{
    public const string StaleSessionNotice = "That terminal is no longer available.";

    bool rendering;
    long navigationVersion;

    WindowSelection? ConnectedSelection => !ui.IsClosing &&
        getSelection() is { Snapshot.Connection: ConnectionState.Connected } selection ? selection : null;

    // Apply queries availability while rendering; only execution rejects render feedback.
    WindowSelection? ActiveSelection => rendering ? null : ConnectedSelection;
    bool SettingsAvailable => !ui.IsClosing && ui.SettingsReady;
    WindowSelection? LaunchSelection => SettingsAvailable ? getSelection() : null;

    public bool CanOpenSettings => SettingsAvailable;

    public void OpenSettings()
    {
        if (CanOpenSettings) ui.ActivateSettings();
    }

    public void DismissPaneStatus()
    {
        if (ui.IsClosing || ui.VisiblePaneStatus is not { } status) return;
        ui.ClearPaneStatus(clearNotice: status.ShowsRetainedNotice);
    }

    public bool CanReconnectMachine(MachineId machine) =>
        ConnectedSelection is { } selection && selection.CanReconnectMachine(machine);

    public void ReconnectMachine(MachineId machine)
    {
        if (ActiveSelection is not { } selection || !selection.CanReconnectMachine(machine)) return;
        rendering = true;
        try { Apply(selection, selection.BeginReconnectMachine(machine)); }
        finally { rendering = false; }
    }

    WindowSelection? SpaceCreationTarget(MachineId machine) =>
        LaunchSelection is { } selection && selection.CanCreateSpace(machine) ? selection : null;

    public bool CanCreateSpace(MachineId machine) => SpaceCreationTarget(machine) != null;

    public void CreateSpaceOnCurrentMachine()
    {
        if (LaunchSelection?.Machine is { } machine) CreateSpace(machine);
    }

    public void CreateSpace(MachineId machine)
    {
        if (rendering || SpaceCreationTarget(machine) is not { } selection) return;
        ApplyAndDismissCard(selection, selection.BeginCreateSpace(machine), alwaysApply: true);
    }

    (WindowSelection Selection, SpaceId Space)? TabCreationTarget =>
        LaunchSelection is { Space: { } space } selection && selection.CanCreateTab(space) ? (selection, space) : null;

    public bool CanCreateTab => TabCreationTarget != null;

    public void CreateTab()
    {
        if (rendering || TabCreationTarget is not (var selection, var space)) return;
        ApplyAndDismissCard(selection, selection.BeginCreateTab(space), alwaysApply: true);
    }

    static bool CanCloseTab(WindowSelection selection, TabTarget target) =>
        IsOnSelectedStrip(selection, target) && selection.CanCloseTab(target.Tab);

    public bool CanCloseTab(TabTarget target) =>
        ConnectedSelection is { } selection && CanCloseTab(selection, target);

    public void CloseCurrentTab()
    {
        if (ActiveSelection is { Machine: { } machine, Space: { } space, Tab: { } tab })
            CloseTab(new(machine, space, tab));
    }

    public void CloseTab(TabTarget target)
    {
        if (ActiveSelection is not { } selection || !CanCloseTab(selection, target)) return;
        rendering = true;
        try
        {
            if (selection.Tab == target.Tab) ui.CaptureCloseFocus();
            Apply(selection, selection.BeginCloseTab(target.Tab));
        }
        finally { rendering = false; }
    }

    public void SelectNextSpace() => SelectAdjacentSpace(previous: false);
    public void SelectPreviousSpace() => SelectAdjacentSpace(previous: true);

    void SelectAdjacentSpace(bool previous)
    {
        if (ActiveSelection is not { } selection) return;
        SpaceTarget? current = selection is { Machine: { } machine, Space: { } space } ? new(machine, space) : null;
        var spaces = selection.Snapshot.Machines.SelectMany(m => m.Spaces)
            .Select(item => new SpaceTarget(item.MachineId, item.Id)).ToArray();
        if (Adjacent(spaces, current, previous) is { } target) SelectSpace(target);
    }

    public void SelectSpace(SpaceTarget target)
    {
        if (ActiveSelection is not { } selection || selection.Snapshot.FindSpace(target.Space)?.MachineId != target.Machine) return;
        bool reselect = IsSelectedSpace(selection, target);
        var change = reselect ? selection.ReselectSpace() : selection.EnterSpace(target.Machine, target.Space);
        ApplyAndDismissCard(selection, change, afterInput: reselect);
    }

    public void DeselectSpace(SpaceTarget target)
    {
        if (ActiveSelection is { } selection && IsSelectedSpace(selection, target))
            ApplyAndDismissCard(selection, selection.EnterSpace(target.Machine));
    }

    public void SelectNextTab() => SelectAdjacentTab(previous: false);
    public void SelectPreviousTab() => SelectAdjacentTab(previous: true);

    void SelectAdjacentTab(bool previous)
    {
        if (ActiveSelection is not { Machine: { } machine, Space: { } space } selection ||
            selection.Snapshot.FindSpace(space) is not { } strip) return;
        if (Adjacent(strip.Tabs.Select(item => item.Id).ToArray(), selection.Tab, previous) is { } tab)
            SelectTab(new(machine, space, tab));
    }

    static T? Adjacent<T>(T[] targets, T? current, bool previous) where T : struct
    {
        if (targets.Length == 0) return null;
        int index = current is { } anchor ? Array.IndexOf(targets, anchor) : -1;
        if (index < 0) return previous ? targets[^1] : targets[0];
        if (targets.Length == 1) return null;
        return targets[(index + (previous ? targets.Length - 1 : 1)) % targets.Length];
    }

    public void SelectTab(TabTarget target)
    {
        if (ActiveSelection is not { } selection || !IsOnSelectedStrip(selection, target)) return;
        ApplyAndDismissCard(selection, selection.ChooseTab(target.Tab));
    }

    public void DismissNotice(AgentAttention notice)
    {
        if (!ui.IsClosing) getNotifications()?.Dismiss(notice);
    }

    public void ActivateNotice(TerminalSessionId session, bool fromBackground = false)
    {
        if (ui.IsClosing || getNotifications() is not { } center) return;
        if (rendering) center.DeferDelivery(ui.AfterInput);
        center.Activate(session, () => SelectPane(session, fromBackground));
    }

    void ShowUnavailable(bool fromBackground)
    {
        if (ui.IsClosing) return;
        if (getSelection()?.HasLiveConnection == true) ui.ShowSessionUnavailable(true);
        if (fromBackground) ui.BringToForeground();
    }

    public void SelectNextAgent() => SelectAdjacentAgent(previous: false);
    public void SelectPreviousAgent() => SelectAdjacentAgent(previous: true);

    void SelectAdjacentAgent(bool previous)
    {
        if (ActiveSelection is not { } selection) return;
        var agents = roster.Project(selection.Snapshot.Agents).SelectMany(group => group.Members)
            .Select(agent => agent.SessionId).ToArray();
        if (Adjacent(agents, selection.Focus, previous) is { } session) SelectPane(session);
    }

    public void SelectPane(TerminalSessionId session) => SelectPane(session, fromBackground: false);

    void SelectPane(TerminalSessionId session, bool fromBackground)
    {
        if (rendering || ui.IsClosing) return;
        if (getSelection() is not { } selection || !selection.CanFocusPane(session))
        {
            ShowUnavailable(fromBackground);
            return;
        }
        var change = selection.FocusPane(session);
        if (change.Snapshot.FindPlacement(session) is not { } placement)
        {
            // The target vanished during the fold. Render only the automatic change.
            rendering = true;
            try { Apply(selection, change); }
            finally { rendering = false; }
            ShowUnavailable(fromBackground);
            return;
        }
        var handoff = ApplyAndDismissCard(selection, change, alwaysApply: true);
        if (ui.IsClosing) return;
        ui.ShowSessionUnavailable(false);
        SetMachineGroupExpanded(placement.Machine.Id, true);
        // A covered mount suppresses normal focus. If Apply already retired the card,
        // the explicit dismissal couldn't hand focus to the ready or still-attaching pane.
        bool focus = !ui.IsActive ? fromBackground : handoff switch {
            CardHandoff.Dismissed => false,
            CardHandoff.Missed => true,
            _ => fromBackground || ui.ReadyPane == session
        };
        // A synchronous activation must never start watching the outgoing pane.
        if (fromBackground) ui.BringToForeground();
        if (focus && !ui.IsClosing) ui.FocusPane(session);
    }

    static bool IsOnSelectedStrip(WindowSelection selection, TabTarget target) =>
        IsSelectedSpace(selection, new(target.Machine, target.Space)) &&
        selection.Snapshot.FindTab(target.Tab)?.SpaceId == target.Space;

    static bool IsSelectedSpace(WindowSelection selection, SpaceTarget target) =>
        selection.Machine == target.Machine && selection.Space == target.Space;

    void Apply(WindowSelection selection, WindowTransition change)
    {
        try { ui.Apply(change); }
        catch
        {
            selection.RestoreUnappliedNavigation(change);
            throw;
        }
    }

    enum CardHandoff { None, Dismissed, Missed }

    CardHandoff ApplyAndDismissCard(WindowSelection selection, WindowTransition change,
        bool afterInput = false, bool alwaysApply = false)
    {
        // A newer request supersedes even a queued dismissal if its own render fails.
        long version = ++navigationVersion;
        rendering = true;
        try
        {
            var dismiss = ui.CaptureCardDismissal();
            // Creation changes availability; exact pane jumps also repaint on reselection.
            if (alwaysApply || change is not { TerminalView: TerminalViewTransition.Keep, Notice: NoticeTransition.Keep })
                Apply(selection, change);
            if (dismiss == null) return CardHandoff.None;
            if (!afterInput) return dismiss(ui.IsActive) ? CardHandoff.Dismissed : CardHandoff.Missed;
            ui.AfterInput(() =>
            {
                if (version == navigationVersion && ActiveSelection != null) dismiss(ui.IsActive);
            });
            return CardHandoff.None;
        }
        finally { rendering = false; }
    }

    public bool CanSelectSidebarMode => !ui.IsClosing;
    public bool CanSetSidebarOpen => !ui.IsClosing;

    public void ToggleSidebar()
    {
        if (CanSetSidebarOpen) SetSidebarOpen(!ui.IsSidebarOpen);
    }

    public void SetSidebarOpen(bool open)
    {
        if (!CanSetSidebarOpen || ui.IsSidebarOpen == open) return;
        ChangeSidebar(() => ui.ShowSidebar(open), preserveFocus: true);
    }

    public void SetMachineGroupExpanded(MachineId id, bool expanded)
    {
        if (ActiveSelection?.Snapshot.FindMachine(id) == null ||
            ui.MachineGroupExpanded(id) is not { } current || current == expanded) return;
        ChangeSidebar(() => ui.ShowMachineGroup(id, expanded));
    }

    public void SetAgentGroupExpanded(AgentStatus status, bool expanded)
    {
        if (ActiveSelection?.Snapshot.Agents.Any(agent => agent.Status == status) != true) return;
        ChangeSidebar(() =>
        {
            if (roster.SetExpanded(status, expanded)) ui.ShowAgentGroup(status, expanded);
        });
    }

    public void ToggleSidebarMode()
    {
        if (CanSelectSidebarMode)
            SelectSidebarMode(ui.CurrentSidebarMode == SidebarMode.Spaces ? SidebarMode.Agents : SidebarMode.Spaces);
    }

    public void SelectSidebarMode(SidebarMode mode)
    {
        if (!CanSelectSidebarMode || ui.CurrentSidebarMode == mode) return;
        ChangeSidebar(() => ui.ShowSidebarMode(mode), preserveFocus: true);
    }

    void ChangeSidebar(Action render, bool preserveFocus = false)
    {
        // A control may report the requested value before the adapter publishes the new state.
        if (rendering) return;
        rendering = true;
        Action? restore = null;
        try
        {
            if (preserveFocus) restore = ui.CaptureTerminalFocus();
            render();
        }
        finally
        {
            rendering = false;
            restore?.Invoke();
        }
    }
}
