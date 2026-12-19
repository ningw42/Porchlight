using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer.HerdrCore;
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

    void RequestViewer(TerminalRef? target, HandoffFocus focus = HandoffFocus.None, bool renew = false)
    {
        // A drop and reconnect can share a repaint. The same Root then needs a fresh attachment.
        if (!renew && requested == target && (target == null || viewerHost?.Mounted?.Retiring != true)) return;
        var outgoing = requested;
        requested = target;
        long version = ++revision;
        session?.Watch(null); // Stop attributing turns to the outgoing Root before XAML moves focus or lays out its successor.
        if (viewerHost != null) releasedPaneFocus = viewerHost.Hide();
        viewerHost = null;
        viewed = null;
        // A removed tab may stay on screen pending its stream result, but never in the hidden cache.
        if (outgoing != null && shown.Snapshot.FindPlacement(HerdrCoreMultiplexer.SessionIdOf(outgoing)) == null) EvictRoot(outgoing);
        AutomationProperties.SetName(PaneHost, "");
        if (target == null || session == null) { SyncWatch(); return; }
        if (renew) EvictRoot(target);
        ShowStatus();
        // Both visibility changes for a warm switch belong to this XAML turn.
        _ = ShowRoot(session, target, version, focus);
        if (viewed == null) SyncWatch();
    }

    async Task ShowRoot(CoreSession gateway, TerminalRef target, long version, HandoffFocus focus)
    {
        bool Current() => !closing && session == gateway && revision == version;
        try
        {
            var expectedFocus = releasedPaneFocus;
            releasedPaneFocus = null;
            if (roots.TryGetValue(target, out var host) && host.Mounted?.Retiring != false)
            {
                EvictRoot(target);
                host = null;
            }
            // Cold cross-space jumps can remove the focused tab during ShowScope.
            // Capture its replacement before waiting for settings or the grant.
            if (host == null) await Task.Yield();
            if (!Current()) return;
            if (focus == HandoffFocus.FromSelection) expectedFocus = WorkspaceFocus();
            if (host == null)
            {
                if (loadingSettings != null) await loadingSettings;
                if (retiringViews.TryGetValue(target, out var closingView)) await closingView;
                if (!Current()) return;
                var snapshot = shown.Snapshot;
                if (snapshot.FindPlacement(HerdrCoreMultiplexer.SessionIdOf(target)) is not { } placement ||
                    placement.Space.Id != SelectedSpace?.Id)
                    throw new CoreException("That terminal or space is no longer available. Choose a live terminal.");
                host = new(new Border());
                roots.Add(target, host);
                WorkspaceViews.Children.Add(host.Host);
                host.Activate(mainActive);
                host.SetInteractive(card == null);
                var execution = snapshot.FindMachine(placement.Session.ExecutionMachineId)!;
                var connection = MountViewer(host, gateway, target, execution.IsLocal, AttachmentRole.Workspace);
                _ = ObserveRoot(target, host, connection);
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
            SyncWatch();
            UpdatePaneName();
            // Give a ready neighbor focus before ShowTerminalTabs removes the focused
            // header. A later dispatcher turn can't distinguish XAML fallback from a user click.
            var focused = WorkspaceFocus();
            bool uncovered = focusOnUncover is { } pending && pending.Revision == version && pending.Marker == focused;
            focusOnUncover = null;
            if (mainActive && card == null && picker == null && (uncovered || focus switch {
                HandoffFocus.FromPane => focused == expectedFocus,
                HandoffFocus.FromSelection => focused == expectedFocus || focused is null || focused == TerminalTabs.SelectedItem ||
                    focused is AgentRow row && row.SessionId == HerdrCoreMultiplexer.SessionIdOf(target),
                _ => false
            }))
                host.Focus();
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            if (viewed == target) { ShowStatus("Could not focus the terminal."); return; }
            ClearSelection();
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
    async Task ObserveRoot(TerminalRef target, ViewerHost host, PaneConnection bridge)
    {
        var end = await bridge.Completion;
        if (closing || !roots.TryGetValue(target, out var current) || current != host) return;
        if (host != viewerHost) { EvictRoot(target); return; }
        selectedExit?.StreamEnded(end.Kind, mainActive && FocusedViewer() == bridge);
        RequestViewer(null);
        EvictRoot(target);
        // The directory owns the notice when it detaches a dropped or removed route.
        if (!end.IsLocalDetach || shown.Directory.IsAvailable(target.MachineId)) ClearTerminalSelection(end.Message);
        RefreshSnapshot();
    }

    void ReleaseSelection()
    {
        var retiring = viewerHost?.Mounted;
        bool focused = mainActive && retiring != null && FocusedViewer() == retiring;
        // Catalog refresh can win the race with ObserveRoot. Distinguish a detach already
        // initiated by Core from our own silent detach when pruning a space.
        var detachingMachine = retiring?.Retiring == true ? requested?.MachineId : null;
        RequestViewer(null);
        if (retiring != null) _ = FinishRetiredPane(retiring, revision, selectionIntent, focused, detachingMachine);
    }

    void EvictRoots(MachineDirectory directory)
    {
        foreach (var (target, host) in roots.ToArray())
        {
            var (owner, space) = directory.LocateRoot(target);
            if (space != null) continue; // ObserveRoot owns stream completion for placed terminals.
            if (requested == target)
            {
                // Catalog removal can precede the last DATA and the authoritative CLOSE.
                if (owner != null && selectedExit != null && host.Mounted?.Retiring == false) continue;
                ReleaseSelection();
            }
            EvictRoot(target);
        }
    }

    async void EvictRoot(TerminalRef target)
    {
        if (!roots.Remove(target, out var host)) return;
        var stopping = host.DismissAsync();
        retiringViews.Add(target, stopping);
        await stopping;
        retiringViews.Remove(target);
        WorkspaceViews.Children.Remove(host.Host);
    }

    // Pruning can force us to detach before either the stream end or the kill reply arrives.
    // Neither cancelling before Start nor an empty CLOSE acknowledgment can cancel a pending kill.
    async Task FinishRetiredPane(PaneConnection retiring, long version, long intent, bool focused, string? detachingMachine)
    {
        await Task.Yield(); // Finish publishing the empty strip even if CLOSE already arrived.
        var end = await retiring.Completion;
        if (version != revision || intent != selectionIntent || closing || session == null || createIntent == intent) return;
        if (end.IsLocalDetach)
        {
            if (detachingMachine != null && shown.Directory.IsAvailable(detachingMachine)) ClearTerminalSelection(end.Message);
            return;
        }
        viewerNotice = end.Message;
        if (card == null) ShowStatus(viewerNotice);
        if (selectedExit == null) return;
        selectedExit.StreamEnded(end.Kind, focused);
        RefreshSnapshot();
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
