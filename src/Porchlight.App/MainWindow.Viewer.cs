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
    readonly Dictionary<TerminalRef, Task> retiringViews = [];
    PaneConnection? awaitingExit;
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
        session?.Watch(null); // Stop attributing turns to the outgoing Root before XAML moves focus or lays out its successor.
        if (viewerHost != null) releasedPaneFocus = viewerHost.Hide();
        viewerHost = null;
        viewed = null;
        AutomationProperties.SetName(PaneHost, "");
        if (target == null || session == null) { SyncWatchAndSidebar(); return; }
        ShowStatus();
        // Both visibility changes for a warm switch belong to this XAML turn.
        _ = ShowRoot(session, target, version, focus);
        if (viewed == null) SyncWatchAndSidebar();
    }

    async Task ShowRoot(CoreSession gateway, TerminalRef target, long version, HandoffFocus focus)
    {
        bool Current() => !closing && session == gateway && revision == version;
        try
        {
            var expectedFocus = focus == HandoffFocus.FromPane ? releasedPaneFocus : WorkspaceFocus();
            releasedPaneFocus = null;
            if (roots.TryGetValue(target, out var host) && host.Mounted?.Retiring != false)
            {
                EvictRoot(target);
                host = null;
            }
            if (host == null)
            {
                await Task.Yield(); // Let selection settle before allocating a new native control.
                if (loadingSettings != null) await loadingSettings;
                if (retiringViews.TryGetValue(target, out var closingView)) await closingView;
                if (!Current()) return;
                var (machine, space) = gateway.Directory.LocateRoot(target);
                if (machine == null || selectedMachine?.Id != machine.Id || space == null || space.Id != selectedSpace?.Id)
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
            var bridge = host.Mounted!;
            if (!await bridge.Ready || !Current() || bridge.Retiring) return;
            viewed = target;
            SyncWatchAndSidebar();
            // The strip can still be showing the previous space during a synchronous reveal.
            await Task.Yield();
            if (!Current() || bridge.Retiring) return;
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

    void StopWaitingForExit()
    {
        _ = awaitingExit?.CloseAsync();
        awaitingExit = null;
    }

    void ReleaseSelection()
    {
        StopWaitingForExit();
        var retiring = viewerHost?.Mounted;
        bool focused = mainActive && retiring != null && FocusedViewer() == retiring;
        RequestViewer(null);
        if (retiring != null) _ = FinishRetiredPane(retiring, revision, selectionIntent, focused);
    }

    void EvictRoots(MachineDirectory directory)
    {
        foreach (var (target, host) in roots.ToArray())
        {
            var (owner, space) = directory.LocateRoot(target);
            var bridge = host.Mounted;
            if (space != null && bridge?.Retiring == false) continue;
            if (requested == target)
            {
                ReleaseSelection();
                // A terminal may leave the strip just before its exit frame. Evict its
                // native view immediately without racing that frame with a local detach.
                if (owner != null && space == null && selectedExit != null && bridge?.Retiring == false && bridge.Ready.IsCompletedSuccessfully)
                    awaitingExit = bridge;
            }
            EvictRoot(target);
        }
    }

    async void EvictRoot(TerminalRef target)
    {
        if (!roots.Remove(target, out var host)) return;
        var stopping = host.DismissAsync(awaitingExit != null && awaitingExit == host.Mounted);
        retiringViews.Add(target, stopping);
        await stopping;
        retiringViews.Remove(target);
        WorkspaceViews.Children.Remove(host.Host);
    }

    // Pruning can force us to detach before either the stream end or the kill reply arrives.
    // Neither cancelling before Start nor an empty CLOSE acknowledgment can cancel a pending kill.
    async Task FinishRetiredPane(PaneConnection retiring, long version, long intent, bool focused)
    {
        await Task.Yield(); // Finish publishing the empty strip even if CLOSE already arrived.
        var end = await retiring.Completion;
        if (awaitingExit == retiring) awaitingExit = null;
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
