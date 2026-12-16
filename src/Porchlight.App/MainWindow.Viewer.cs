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
    (long Revision, object? Marker)? focusOnUncover;
    TerminalRef? requested;
    readonly Dictionary<TerminalRef, ViewerHost> roots = [];
    readonly HashSet<Task> retiringViews = [];
    ViewerHost? viewerHost;
    object? releasedPaneFocus; // Where XAML put focus when it hid the focused terminal.
    long revision;

    object? WorkspaceFocus() => ViewerHost.SafeFocusMarker(viewerHost?.Host ?? PaneHost);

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
        foreach (var host in roots.Values) Apply(host);
        Apply(cardView);
        if (failed) ShowStatus(failure);
        else if (changed && Status.Text == failure) ShowStatus();
    }

    void RequestViewer(TerminalRef? target, HandoffFocus focus = HandoffFocus.None)
    {
        if (requested == target) return;
        requested = target;
        long version = ++revision;
        if (viewerHost != null) releasedPaneFocus = viewerHost.Hide();
        viewerHost = null;
        viewed = null;
        AutomationProperties.SetName(PaneHost, "");
        if (target == null || session == null) { SyncWatchAndSidebar(); return; }
        ShowStatus();
        // Both visibility changes for a warm switch belong to this XAML turn.
        _ = ShowRoot(session, target, version, focus);
        SyncWatchAndSidebar();
    }

    async Task ShowRoot(CoreSession gateway, TerminalRef target, long version, HandoffFocus focus)
    {
        bool Current() => !closing && session == gateway && revision == version;
        try
        {
            if (!roots.TryGetValue(target, out var host))
            {
                await Task.Yield(); // Let selection settle before allocating a new native control.
                if (loadingSettings != null) await loadingSettings;
                if (!Current()) return;
                var directory = gateway.Directory;
                var machine = directory.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
                if (machine == null || selectedMachine?.Id != machine.Id || selectedSpace == null ||
                    directory.StartupSpace(machine, target.Address)?.Id != selectedSpace.Id)
                    throw new CoreException("That terminal or space is no longer available. Choose a live terminal.");
                host = new(new Border());
                roots.Add(target, host);
                WorkspaceViews.Children.Add(host.Host);
                host.Activate(mainActive);
                host.SetInteractive(card == null);
                var connection = MountViewer(host, gateway, target, machine.IsLocal, AttachmentRole.Workspace);
                _ = ObserveRoot(gateway, target, host, connection);
            }
            else
            {
                if (sidebarAnimation != null || instantCollapse != InstantCollapse.None) UpdateSidebar();
                host.Reveal(mainActive, card == null);
            }
            viewerHost = host;
            var expectedFocus = focus == HandoffFocus.FromPane ? releasedPaneFocus : WorkspaceFocus();
            releasedPaneFocus = null;
            var bridge = host.Mounted!;
            if (!await bridge.Ready || !Current() || bridge.Completion.IsCompleted) return;
            viewed = target;
            SyncWatchAndSidebar();
            // The strip can still be showing the previous space during a synchronous reveal.
            await Task.Yield();
            if (!Current() || bridge.Completion.IsCompleted) return;
            if (TerminalTabs.SelectedItem is TabViewItem tab) AutomationProperties.SetName(PaneHost, AutomationProperties.GetName(tab));
            var focused = WorkspaceFocus();
            bool uncovered = focusOnUncover is { } pending && pending.Revision == version && pending.Marker == focused;
            focusOnUncover = null;
            if (mainActive && card == null && picker == null && (uncovered || focus switch {
                HandoffFocus.FromPane => focused == expectedFocus,
                HandoffFocus.FromSelection => focused == expectedFocus || focused is null || focused == TerminalTabs.SelectedItem ||
                    focused is AgentRow row && row.Target == target,
                _ => false
            }))
                host.Focus();
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            if (viewed == target) { ShowStatus("Could not focus the terminal."); return; }
            TrackSelection(null);
            RequestViewer(null);
            EvictRoot(target);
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
            else if (host.Focused) copies.PostProgramWrite(text);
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

    // One completion observer per mounted control, independent of how often it is selected.
    async Task ObserveRoot(CoreSession gateway, TerminalRef target, ViewerHost host, PaneConnection bridge)
    {
        var end = await bridge.Completion;
        if (closing || !roots.TryGetValue(target, out var current) || current != host) return;
        if (host != viewerHost) { EvictRoot(target); return; }
        selectedExit?.StreamEnded(end.Kind, mainActive && FocusedViewer() == bridge);
        RequestViewer(null);
        EvictRoot(target);
        ClearTerminalSelection(end.Message);
        RefreshList(gateway);
    }

    void ReleaseSelection()
    {
        var retiring = viewerHost?.Mounted;
        bool focused = mainActive && retiring != null && FocusedViewer() == retiring;
        RequestViewer(null);
        if (retiring != null) _ = FinishRetiredPane(retiring, revision, selectionIntent, focused);
    }

    void EvictRoots(MachineDirectory directory)
    {
        foreach (var target in roots.Keys.ToArray())
        {
            var machine = directory.Machines.FirstOrDefault(m => m.Id == target.MachineId && m.Available);
            if (machine != null && directory.StartupSpace(machine, target.Address) != null) continue;
            if (requested == target) ReleaseSelection();
            EvictRoot(target);
        }
    }

    async void EvictRoot(TerminalRef target)
    {
        if (!roots.Remove(target, out var host)) return;
        var stopping = host.DismissAsync();
        retiringViews.Add(stopping);
        await stopping;
        retiringViews.Remove(stopping);
        WorkspaceViews.Children.Remove(host.Host);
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

    PaneConnection? FocusedViewer()
    {
        var view = cardView ?? viewerHost;
        return !closing && view?.Mounted != null && view.HasKeyboardFocus() ? view.Mounted : null;
    }

    void RestorePaneFocus(PaneConnection? captured)
    {
        var view = cardView ?? viewerHost;
        if (closing || captured == null || view == null || captured != view.Mounted) return;
        try { view.Focus(); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}
