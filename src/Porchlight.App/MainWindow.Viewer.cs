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
    ViewerHost? auxiliary;
    object? focusAfterCover = new object();
    (long Revision, object? Marker)? focusOnUncover;
    Task releasingAuxiliary = Task.CompletedTask;
    TerminalRef? requested;
    readonly ViewerHost viewerHost;
    object? releasedPaneFocus; // Where XAML put focus when it removed the focused terminal.
    long revision;
    Task changingViewer = Task.CompletedTask;

    void ApplyLiveTerminalOptions(TerminalOptions next)
    {
        if (closing) return;
        const string failure = "Could not apply the appearance to this terminal.";
        bool failed = false, changed = false;
        void Apply(ViewerHost? host)
        {
            try { changed |= host?.ApplyOptions(next) == true; }
            catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { failed = true; }
        }
        Apply(viewerHost);
        Apply(auxiliary);
        if (failed) ShowStatus(failure);
        else if (changed && Status.Text == failure) ShowStatus();
    }

    // Keep the outgoing renderer alive until its stream finishes. Only the latest choice may open a pane.
    void RequestViewer(TerminalRef? target, HandoffFocus focus = HandoffFocus.None)
    {
        if (requested == target) return;
        requested = target;
        viewed = null;
        SyncWatchAndSidebar();
        long version = ++revision;
        _ = viewerHost.Retire();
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
            TrackSelection(null);
            requested = null;
            ClearTerminalSelection(ex is CoreException ? ex.Message : "Could not host the terminal. Check the native helper and Windows App Runtime, then select a terminal again.");
        }
    }

    PaneConnection MountViewer(ViewerHost host, CoreSession gateway, TerminalRef target, bool isLocal, AttachmentRole role)
    {
        // Settle any transition started while waiting for settings or the outgoing renderer.
        if (sidebarAnimation != null || instantCollapse != InstantCollapse.None) UpdateSidebar();
        // TermControl requires native settings at construction. Give the same snapshot to the
        // connection before Start, so its initial blink precedes the program's first DATA.
        var initial = terminalOptions.Current;
        var bridge = new PaneConnection(gateway, target, role, initial);
        bool Current() => !closing && host.AcceptsGestures(bridge);
        var dispatcher = DispatcherQueue;
        var copies = new PaneClipboardWrites(drain => dispatcher.TryEnqueue(drain.Invoke),
            () => host.Focused && terminalOptions.Current.AllowOsc52ClipboardWrite, WriteClipboardIfCurrent);
        void WriteClipboardIfCurrent(string text) {
            if (!Current()) return;
            try { SetClipboardText(text); }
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
        host.Mount((ulong)WinRT.Interop.WindowNative.GetWindowHandle(this), initial, bridge, Copy, Paste, Open);
        return bridge;
    }

    void MountPane(CoreSession gateway, TerminalRef target, bool isLocal, string label, long version, HandoffFocus focus, object? expectedFocus)
    {
        var bridge = MountViewer(viewerHost, gateway, target, isLocal, AttachmentRole.Workspace);
        bool Current() => version == revision && viewerHost.Mounted == bridge && !closing;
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
                    bool uncovered = focusOnUncover is { } pending && pending.Revision == version && pending.Marker == focused;
                    focusOnUncover = null;
                    if (mainActive && auxiliary == null && (uncovered || focus switch {
                        HandoffFocus.FromPane => focused == expectedFocus,
                        HandoffFocus.FromSelection => focused == expectedFocus || focused is null || focused == TerminalTabs.SelectedItem ||
                            focused is AgentRow row && row.Target == target,
                        _ => false
                    }))
                        viewerHost.Focus();
                }
                catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { ShowStatus("Could not focus the terminal."); }
            }
            var end = await bridge.Completion;
            if (!Current()) return;
            selectedExit?.StreamEnded(end.Kind, mainActive && FocusedViewer() == bridge);
            RequestViewer(null);
            ClearTerminalSelection(end.Message);
            RefreshList(gateway);
        }
    }

    // Pruning can force us to detach before either the stream end or the kill reply arrives.
    // Neither cancelling before Start nor an empty CLOSE acknowledgment can cancel a pending kill.
    async Task FinishRetiredPane(PaneConnection retiring, long version, long intent, bool focused)
    {
        await Task.Yield(); // Finish publishing the empty strip even if CLOSE already arrived.
        var end = await retiring.Completion;
        if (version != revision || intent != selectionIntent || closing || session == null || createIntent == intent) return;
        if (end.IsLocalDetach) return;
        viewerNotice = end.Message;
        if (card == null) ShowStatus(viewerNotice);
        if (selectedExit == null) return;
        selectedExit.StreamEnded(end.Kind, focused);
        RefreshList(session);
    }

    partial void ObserveFixtureDelivery(string text, Task delivery);

#if !HYPERLINK_FIXTURE
    static void SetClipboardText(string text)
    {
        var data = new DataPackage(); data.SetText(text); Clipboard.SetContent(data);
    }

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
        await viewerHost.Retire();
        if (viewerHost.TryClose(out var focus)) releasedPaneFocus = focus;
    }

    // The caller owns layout and chrome. Cover before native Start, not after the grant.
    async Task<bool> OpenAuxiliaryAsync(Border host, TerminalRef target, double widthShare)
    {
        if (closing || auxiliary != null || session is not { } gateway) throw new InvalidOperationException();
        var view = auxiliary = new ViewerHost(host, widthShare);
        bool backstage = host == BackstageHost;
        bool opened = false;
        try
        {
            SyncWatchAndSidebar();
            bool hadFocus = viewerHost.HasKeyboardFocus();
            viewerHost.SetInteractive(false);
            // Give the loading card a stable focus owner; a delayed grant may
            // take it back only if the user hasn't moved elsewhere since.
            if (backstage && mainActive) DismissBackstage.Focus(FocusState.Programmatic);
            focusAfterCover = hadFocus || backstage ? viewerHost.SafeFocusMarker() : new object();
            await releasingAuxiliary;
            if (loadingSettings != null) await loadingSettings;
            if (view != auxiliary || closing) return false;
            var directory = gateway.Directory;
            var machine = directory.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
            if (session != gateway || machine == null || (backstage
                ? !directory.Backstage.Any(t => t.Target == target)
                : directory.StartupSpace(machine, target.Address) == null))
                throw new CoreException("That terminal or machine is no longer available.");
            view.Activate(mainActive);
            var bridge = MountViewer(view, gateway, target, machine.IsLocal, AttachmentRole.Auxiliary);
            if (!await bridge.Ready || view != auxiliary || closing) return false;
            if (mainActive && !bridge.Completion.IsCompleted && viewerHost.SafeFocusMarker() == focusAfterCover) view.Focus();
            focusAfterCover = new object();
            opened = true;
            _ = ObserveEnd();
            return true;

            async Task ObserveEnd()
            {
                var end = await bridge.Completion;
                if (view != auxiliary || closing) return;
                if (backstage) CardEnded(end);
                else await CloseAuxiliaryAsync();
            }
        }
        finally
        {
            if (!opened && view == auxiliary)
            {
                if (backstage) DismissCard();
                else await CloseAuxiliaryAsync();
            }
        }
    }

    Task CloseAuxiliaryAsync()
    {
        if (auxiliary is not { } view) return releasingAuxiliary;
        bool restore = !closing && mainActive && (view.HasKeyboardFocus() || viewerHost.SafeFocusMarker() == focusAfterCover);
        focusAfterCover = new object();
        auxiliary = null;
        if (view.Mounted != null) releasingAuxiliary = view.DismissAsync();
        if (!closing && card == null)
        {
            viewerHost.SetInteractive(true);
            SyncWatchAndSidebar();
            if (restore && ReadyPane != null) RestorePaneFocus(viewerHost.Mounted);
        }
        return releasingAuxiliary;
    }

    PaneConnection? FocusedViewer()
    {
        var view = auxiliary ?? viewerHost;
        return !closing && view.Mounted != null && view.HasKeyboardFocus() ? view.Mounted : null;
    }

    void RestorePaneFocus(PaneConnection? captured)
    {
        var view = auxiliary ?? viewerHost;
        if (closing || captured == null || captured != view.Mounted) return;
        try { view.Focus(); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}
