using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum SidebarMode { Spaces, Agents }
public readonly record struct TabTarget(MachineId Machine, SpaceId Space, TabId Tab);

public interface WindowUI
{
    bool IsClosing { get; }
    void Apply(WindowTransition change);
    // Return a dismissal for this card instance only, or null if nothing covers the pane.
    Action? CaptureCardDismissal();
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

public sealed class WindowOperations(WindowUI ui, AgentRoster roster, Func<WindowSelection?> getSelection)
{
    bool rendering;
    long navigationVersion;

    WindowSelection? ActiveSelection => !ui.IsClosing && !rendering &&
        getSelection() is { Snapshot.Connection: ConnectionState.Connected } selection ? selection : null;

    public void SelectSpace(MachineId machine, SpaceId space)
    {
        if (ActiveSelection is not { } selection || selection.Snapshot.FindSpace(space)?.MachineId != machine) return;
        bool reselect = selection.Space == space;
        var change = reselect ? selection.ReselectSpace() : selection.EnterSpace(machine, space);
        Navigate(selection, change, afterInput: reselect);
    }

    public void DeselectSpace(MachineId machine, SpaceId space)
    {
        if (SelectionIn(machine, space) is { } selection) Navigate(selection, selection.EnterSpace(machine));
    }

    public void SelectTab(TabTarget target)
    {
        var (machine, space, tab) = target;
        if (SelectionIn(machine, space) is not { } selection || selection.Snapshot.FindTab(tab)?.SpaceId != space) return;
        Navigate(selection, selection.ChooseTab(tab));
    }

    WindowSelection? SelectionIn(MachineId machine, SpaceId space) =>
        ActiveSelection is { } selection && selection.Machine == machine && selection.Space == space ? selection : null;

    void Navigate(WindowSelection selection, WindowTransition change, bool afterInput = false)
    {
        // A newer request supersedes even a queued dismissal if its own render fails.
        long version = ++navigationVersion;
        rendering = true;
        try
        {
            var dismiss = ui.CaptureCardDismissal();
            if (change is not { TerminalView: TerminalViewTransition.Keep, Notice: NoticeTransition.Keep, Card: null })
            {
                try { ui.Apply(change); }
                catch
                {
                    selection.RestoreUnappliedNavigation(change);
                    throw;
                }
            }
            if (dismiss == null) return;
            if (!afterInput) dismiss();
            else ui.AfterInput(() =>
            {
                if (version == navigationVersion && ActiveSelection != null) dismiss();
            });
        }
        finally { rendering = false; }
    }

    public bool CanSelectSidebarMode => !ui.IsClosing;
    public bool CanSetSidebarOpen => !ui.IsClosing;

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
