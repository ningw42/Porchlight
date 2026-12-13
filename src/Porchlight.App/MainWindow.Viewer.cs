using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    readonly TerminalOptionsState terminalOptions = new();
    TerminalOptionsSession? mountedViewer;
    TerminalRef? requested;
    PaneConnection? connection;
    readonly ViewerHost viewerHost;
    bool insidePane;
    object? releasedPaneFocus; // Where XAML put focus when it removed the focused terminal.
    long revision;
    Task changingViewer = Task.CompletedTask;

    void ApplyLiveTerminalOptions(TerminalOptions next)
    {
        if (closing || mountedViewer is not { } viewer) return;
        const string failure = "Could not apply the appearance to this terminal.";
        try
        {
            if (!viewer.Apply(next)) return;
            if (Status.Text == failure) ShowStatus();
        }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex))
        {
            // Leave the attachment alive. The next edit retries from the last successful state.
            ShowStatus(failure);
        }
    }

    // Keep the outgoing renderer alive until its stream finishes. Only the latest choice may open a pane.
    void RequestViewer(TerminalRef? target, HandoffFocus focus = HandoffFocus.None)
    {
        if (requested == target) return;
        requested = target;
        viewed = null;
        SyncWatchAndSidebar();
        mountedViewer = null; // Stop applying edits to the outgoing control immediately.
        long version = ++revision;
        if (connection != null) _ = connection.CloseAsync();
        AutomationProperties.SetName(PaneHost, "");
        if (target != null) ShowStatus();
        changingViewer = ChangeViewer(changingViewer, version, session, target, focus);
    }

    async Task ChangeViewer(Task previous, long version, CoreSession? gateway, TerminalRef? target, HandoffFocus focus)
    {
        await Task.Yield(); // let selection and its focus change settle before replacing native content
        try
        {
            object? selectionFocus;
            try
            {
                selectionFocus = version == revision && focus == HandoffFocus.FromSelection && PaneHost.XamlRoot != null ? viewerHost.FocusMarker() : null;
            }
            finally { await previous; } // Snapshot focus before waiting, but never clean up ahead of the previous handoff.
            if (version != revision) return;
            await RemovePane();
            if (loadingSettings != null) await loadingSettings;
            if (version != revision || closing || target == null || gateway == null || session != gateway) return;
            var directory = gateway.Directory;
            var machine = directory.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
            var terminal = machine != null && selectedSpace != null && selectedMachine?.Id == machine.Id ?
                directory.TerminalsIn(machine, selectedSpace).FirstOrDefault(t => t.Address == target.Address) : null;
            if (machine == null || terminal == null) throw new CoreException("That terminal or space is no longer available. Choose a live terminal.");
            MountPane(gateway, target, machine.IsLocal, terminal.Label, version, focus,
                focus == HandoffFocus.FromPane ? releasedPaneFocus : selectionFocus);
            releasedPaneFocus = null;
        }
        catch (Exception ex)
        {
            try { await RemovePane(); }
            catch (Exception cleanup) { System.Diagnostics.Debug.WriteLine(cleanup); } // Report the original error; unblock later handoffs.
            if (version != revision || closing) return;
            selectedExit?.Cancel();
            requested = null;
            ClearTerminalSelection(ex is CoreException ? ex.Message : "Could not host the terminal. Check the native helper and Windows App Runtime, then select a terminal again.");
        }
    }

    void MountPane(CoreSession gateway, TerminalRef target, bool isLocal, string label, long version, HandoffFocus focus, object? selectionFocus)
    {
        // TermControl requires native settings at construction. Give the same snapshot to the
        // connection before Start, so its initial blink precedes the program's first DATA.
        var initial = terminalOptions.Current;
        var bridge = connection = new PaneConnection(gateway, target.MachineId, target.Address, initial);
        bool Current() => version == revision && connection == bridge && !closing;
        var dispatcher = DispatcherQueue;
        var copies = new PaneClipboardWrites(drain => dispatcher.TryEnqueue(drain.Invoke),
            () => IsPaneFocused && terminalOptions.Current.AllowOsc52ClipboardWrite, WriteClipboardIfCurrent);
        void WriteClipboardIfCurrent(string text) {
            if (!Current()) return;
            try { var data = new DataPackage(); data.SetText(text); Clipboard.SetContent(data); }
            catch { if (Current()) ShowStatus("Clipboard unavailable."); }
        }
        void Copy(object _, string text) {
            // Copy gestures arrive on the UI thread; VT writes arrive under the renderer's output lock.
            if (dispatcher.HasThreadAccess) copies.WriteUserCopy(text);
            else copies.PostProgramWrite(text);
        }
        async void Paste(object sender, TypedEventHandler<object, string> pasteText) {
            if (!Current()) return;
            try {
                var content = Clipboard.GetContent();
                if (content.Contains(StandardDataFormats.Text)) {
                    var text = await content.GetTextAsync();
                    if (Current()) pasteText(null!, text);
                }
            } catch { if (Current()) ShowStatus("Clipboard unavailable."); }
        }
        void Open(object sender, string text) => dispatcher.TryEnqueue(() =>
        {
            var delivery = Current() && TerminalHyperlink.Resolve(text, isLocal) is { } link
                ? Task.Run(() => link.Open(OpenWithShell)) : Task.CompletedTask;
            ObserveFixtureDelivery(text, delivery);
        });
        mountedViewer = viewerHost.Mount((ulong)WinRT.Interop.WindowNative.GetWindowHandle(this), initial, bridge, Copy, Paste, Open);
        _ = WatchPane();

        async Task WatchPane()
        {
            if (await bridge.Ready && !bridge.Completion.IsCompleted && Current())
            {
                viewed = target;
                SyncWatchAndSidebar();
                AutomationProperties.SetName(PaneHost, TerminalTabs.SelectedItem is TabViewItem tab ? AutomationProperties.GetName(tab) : label);
                ShowStatus();
                // A spontaneous exit may carry only the outgoing pane’s focus, never a sidebar control’s.
                try
                {
                    var focused = viewerHost.FocusMarker();
                    if (mainActive && (focus switch {
                        HandoffFocus.FromPane => focused == selectionFocus,
                        HandoffFocus.FromSelection => focused == selectionFocus || focused is null || focused == TerminalTabs.SelectedItem ||
                            focused is AgentRow row && row.Target == target,
                        _ => false
                    }))
                        viewerHost.Focus();
                }
                catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { ShowStatus("Could not focus the terminal."); }
            }
            var end = await bridge.Completion;
            if (!Current()) return;
            selectedExit?.StreamEnded(end.Kind, mainActive && FocusedPaneRevision() == version);
            RequestViewer(null);
            ClearTerminalSelection(end.Message);
            RefreshList(gateway);
        }
    }

    // Catalog removal after an accepted kill can retire the pane before WatchPane gets its
    // completion callback. A real exit still belongs to this empty selection, not the next one.
    async Task ShowRetiredExit(PaneConnection retiring, long version, long intent)
    {
        var end = await retiring.Completion;
        if (end.Kind == EndKind.Exited && version == revision && intent == selectionIntent &&
            !closing && session != null && requested == null && !creating)
            ShowStatus(viewerNotice = end.Message);
    }

    partial void ObserveFixtureDelivery(string text, Task delivery);

#if !HYPERLINK_FIXTURE
    static void OpenWithShell(string destination) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(destination) { UseShellExecute = true, ErrorDialog = false })?.Dispose();
#endif

    void ClearTerminalSelection(string notice)
    {
        viewerNotice = notice;
        updatingSelection = true;
        try { TerminalTabs.SelectedItem = null; }
        finally { updatingSelection = false; }
        SelectionStatus(); Controls();
    }

    async Task RemovePane()
    {
        var bridge = connection;
        mountedViewer = null; connection = null; insidePane = false;
        if (bridge != null) await bridge.CloseAsync();
        // Release any size held on the outgoing surface; mount the next viewer at its settled grid.
        if (sidebarAnimation != null || heldSurface != null) UpdateSidebar();
        if (bridge != null)
        {
            // Focus can change between stream completion and teardown. Only inherit the automatic
            // fallback if the outgoing pane still owned focus at the moment it was unparented.
            bool hadFocus = ReferenceEquals(SafeFocusMarker(), PaneHost);
            viewerHost.Close();
            releasedPaneFocus = hadFocus ? SafeFocusMarker() : new object();
        }
    }

    object? SafeFocusMarker()
    {
        try { return viewerHost.FocusMarker(); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); return new object(); }
    }

    long? FocusedPaneRevision()
    {
        if (closing || mountedViewer == null) return null;
        try { return viewerHost.HasKeyboardFocus() ? revision : null; }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); return null; }
    }

    void RestorePaneFocus(long? capturedRevision)
    {
        if (closing || mountedViewer == null || revision != capturedRevision) return;
        try { viewerHost.Focus(); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    void PaneGotFocus(object sender, RoutedEventArgs args) { insidePane = true; SendFocus(); }
    void PaneLostFocus(object sender, RoutedEventArgs args) { insidePane = false; SendFocus(); }
    bool IsPaneFocused => !closing && mainActive && insidePane;
    void SendFocus() => connection?.Focus(IsPaneFocused);
}
