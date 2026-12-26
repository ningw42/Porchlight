using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class WindowOperationsTests
{
    [TestMethod]
    public void ClosingAfterCheckingAvailabilityPreventsSelection()
    {
        var ui = new RecordingWindowUI();
        var operations = new WindowOperations(ui);
        Assert.IsTrue(operations.CanSelectSidebarMode);
        ui.IsClosing = true;
        operations.SelectSidebarMode(SidebarMode.Agents);

        Assert.IsFalse(operations.CanSelectSidebarMode);
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod]
    public void SelectionDuringRenderDoesNotReplayAndFailedRenderStillRestoresFocus()
    {
        var ui = new RecordingWindowUI();
        var operations = new WindowOperations(ui);
        ui.Rendering = mode =>
        {
            ui.Rendering = null;
            operations.SelectSidebarMode(mode);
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
        var operations = new WindowOperations(ui);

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
    public SidebarMode CurrentSidebarMode { get; private set; } = SidebarMode.Spaces;
    public bool TerminalFocused { get; init; } = true;
    public Action<SidebarMode>? Rendering { get; set; }

    public Action? CaptureTerminalFocus()
    {
        if (!TerminalFocused) return null;
        Events.Add("capture");
        return () => Events.Add("restore");
    }

    public void ShowSidebarMode(SidebarMode mode)
    {
        Rendering?.Invoke(mode);
        CurrentSidebarMode = mode;
        Events.Add(mode.ToString());
    }
}
