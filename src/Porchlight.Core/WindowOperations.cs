using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum SidebarMode { Spaces, Agents }

public interface WindowUI
{
    bool IsClosing { get; }
    MultiplexerSnapshot Snapshot { get; }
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

public sealed class WindowOperations(WindowUI ui, AgentRoster roster)
{
    bool renderingSidebar;

    public bool CanSelectSidebarMode => !ui.IsClosing;
    public bool CanSetSidebarOpen => !ui.IsClosing;

    public void SetSidebarOpen(bool open)
    {
        if (!CanSetSidebarOpen || ui.IsSidebarOpen == open) return;
        ChangeSidebar(() => ui.ShowSidebar(open), preserveFocus: true);
    }

    public void SetMachineGroupExpanded(MachineId id, bool expanded)
    {
        if (ui.IsClosing || ui.Snapshot.FindMachine(id) == null ||
            ui.MachineGroupExpanded(id) is not { } current || current == expanded) return;
        ChangeSidebar(() => ui.ShowMachineGroup(id, expanded));
    }

    public void SetAgentGroupExpanded(AgentStatus status, bool expanded)
    {
        if (ui.IsClosing || !ui.Snapshot.Agents.Any(agent => agent.Status == status)) return;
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
