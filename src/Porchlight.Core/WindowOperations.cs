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
    bool renderingSidebar, navigating;

    WindowSelection? ActiveSelection => !ui.IsClosing && !navigating &&
        getSelection() is { Snapshot.Connection: ConnectionState.Connected } selection ? selection : null;

    public void SelectSpace(MachineId machine, SpaceId space)
    {
        if (ActiveSelection is not { } selection || selection.Snapshot.FindSpace(space)?.MachineId != machine) return;
        bool reselect = selection.Space == space;
        var change = reselect ? selection.ReselectSpace() : selection.EnterSpace(machine, space);
        Navigate(change, afterInput: reselect);
    }

    public void DeselectSpace(MachineId machine, SpaceId space)
    {
        if (SelectionIn(machine, space) is { } selection) Navigate(selection.EnterSpace(machine));
    }

    public void SelectTab(TabTarget target)
    {
        var (machine, space, tab) = target;
        if (SelectionIn(machine, space) is not { } selection || selection.Snapshot.FindTab(tab)?.SpaceId != space) return;
        Navigate(selection.Tab == tab ? selection.ReselectInPlace() : selection.ChooseTab(tab));
    }

    WindowSelection? SelectionIn(MachineId machine, SpaceId space) =>
        ActiveSelection is { } selection && selection.Machine == machine && selection.Space == space ? selection : null;

    void Navigate(WindowTransition? change, bool afterInput = false)
    {
        navigating = true;
        try
        {
            var dismiss = ui.CaptureCardDismissal();
            if (change != null) ui.Apply(change);
            if (dismiss == null) return;
            if (!afterInput) dismiss();
            else ui.AfterInput(() =>
            {
                if (ActiveSelection != null) dismiss();
            });
        }
        finally { navigating = false; }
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
        if (ui.IsClosing || getSelection()?.Snapshot.FindMachine(id) == null ||
            ui.MachineGroupExpanded(id) is not { } current || current == expanded) return;
        ChangeSidebar(() => ui.ShowMachineGroup(id, expanded));
    }

    public void SetAgentGroupExpanded(AgentStatus status, bool expanded)
    {
        if (ui.IsClosing || getSelection()?.Snapshot.Agents.Any(agent => agent.Status == status) != true) return;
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
        if (renderingSidebar) return;
        renderingSidebar = true;
        Action? restore = null;
        try
        {
            if (preserveFocus) restore = ui.CaptureTerminalFocus();
            render();
        }
        finally
        {
            renderingSidebar = false;
            restore?.Invoke();
        }
    }
}
