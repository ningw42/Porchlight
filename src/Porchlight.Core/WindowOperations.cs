namespace Porchlight.Core;

public enum SidebarMode { Spaces, Agents }

public interface WindowUI
{
    bool IsClosing { get; }
    SidebarMode CurrentSidebarMode { get; }
    void ShowSidebarMode(SidebarMode mode);
    // Return a restore action for the same still-mounted view, or null for non-terminal focus.
    Action? CaptureTerminalFocus();
}

public sealed class WindowOperations(WindowUI ui)
{
    bool changingSidebarMode;

    public bool CanSelectSidebarMode => !ui.IsClosing;

    public void ToggleSidebarMode()
    {
        if (CanSelectSidebarMode)
            SelectSidebarMode(ui.CurrentSidebarMode == SidebarMode.Spaces ? SidebarMode.Agents : SidebarMode.Spaces);
    }

    public void SelectSidebarMode(SidebarMode mode)
    {
        if (!CanSelectSidebarMode || changingSidebarMode || ui.CurrentSidebarMode == mode) return;
        var restore = ui.CaptureTerminalFocus();
        changingSidebarMode = true;
        try { ui.ShowSidebarMode(mode); }
        finally
        {
            changingSidebarMode = false;
            restore?.Invoke();
        }
    }
}
