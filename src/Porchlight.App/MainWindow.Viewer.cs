using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    readonly TerminalOptionsState terminalOptions = new();
    (ViewerToken Token, object? Marker)? focusOnReady;
    TerminalSessionId? requested;
    readonly Dictionary<TerminalSessionId, ViewerHost> roots = [];
    readonly Dictionary<TerminalSessionId, Task> retiringViews = [];
    ViewerHost? viewerHost;
    object? releasedPaneFocus; // Where XAML put focus when it hid the focused terminal.
    ViewerToken activeToken;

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

    void ApplyViewer(ViewerTransition change, out bool captureCloseFocus)
    {
        captureCloseFocus = false;
        switch (change)
        {
            case ViewerTransition.Clear:
                activeToken = default;
                RequestViewer(null);
                break;
            // A removed pane can still receive trailing output. Once its stream
            // starts ending, unmount it but keep the token until the drain finishes.
            case ViewerTransition.Keep when requested is { } pane && shown.FindPlacement(pane) == null && viewerHost?.Mounted?.Retiring == true:
            case ViewerTransition.Release:
                var retiring = viewerHost?.Mounted;
                bool focused = mainActive && retiring != null && FocusedViewer() == retiring;
                var outgoing = requested;
                RequestViewer(null);
                if (outgoing is { } id) EvictRoot(id);
                if (retiring != null) _ = FinishRetiredPane(retiring, activeToken, focused);
                break;
            case ViewerTransition.Select select:
                var focus = card == null ? select.Focus : HandoffFocus.None;
                if (focus == HandoffFocus.FromClose)
                {
                    var current = WorkspaceFocus();
                    if (current != null && current != closeFocus && current != releasedPaneFocus &&
                        !ReferenceEquals(current, viewerHost?.Host) && current != TerminalTabs.SelectedItem)
                        focus = HandoffFocus.None;
                }
                closeFocus = null;
                activeToken = select.Token;
                RequestViewer(select.Pane, focus, select.Renew);
                captureCloseFocus = focus == HandoffFocus.FromClose && viewed == null;
                break;
        }
    }

    void RequestViewer(TerminalSessionId? target, HandoffFocus focus = HandoffFocus.None, bool renew = false)
    {
        if (requested == null && target == null) return;
        requested = target;
        notifications?.SuspendWatch(); // Stop attributing turns to the outgoing Root before XAML moves focus or lays out its successor.
        if (viewerHost != null) releasedPaneFocus = viewerHost.Hide();
        viewerHost = null;
        viewed = null;
        AutomationProperties.SetName(PaneHost, "");
        if (target is not { } id || !Connected)
        {
            SyncNotifications();
            return;
        }
        // A drop and reconnect can share a repaint. The same Root then needs a fresh attachment.
        if (renew) EvictRoot(id);
        ShowStatus(viewerNotice.Text ?? "", viewerNotice.Scope);
        // Both visibility changes for a warm switch belong to this XAML turn.
        _ = ShowRoot(id, activeToken, focus);
        if (viewed == null) SyncNotifications();
    }

    async Task ShowRoot(TerminalSessionId target, ViewerToken token, HandoffFocus focus)
    {
        bool Current() => !closing && Connected && activeToken == token && requested == target;
        try
        {
            var expectedFocus = releasedPaneFocus;
            releasedPaneFocus = null;
            if (roots.TryGetValue(target, out var host) && host.Mounted?.Retiring != false)
            {
                EvictRoot(target);
                host = null;
            }
            // A warm close can focus synchronously. For a cold close, Apply records XAML's
            // replacement focus before yielding to user input, never after this await.
            if (focus == HandoffFocus.FromClose)
                focus = host == null ? HandoffFocus.None : HandoffFocus.FromSelection;
            if (host == null) await Task.Yield();
            if (!Current()) return;
            if (focus == HandoffFocus.FromSelection) expectedFocus = WorkspaceFocus();
            PaneConnection bridge;
            if (host == null)
            {
                if (loadingSettings != null) await loadingSettings;
                if (retiringViews.TryGetValue(target, out var closingView)) await closingView;
                if (!Current()) return;
                if (shown.FindPlacement(target) is not { } placement || placement.Space.Id != SelectedSpace?.Id)
                {
                    Apply(selection.ViewerHostingFailed(token, "That terminal or space is no longer available. Choose a live terminal."));
                    return;
                }
                host = new(new Border());
                roots.Add(target, host);
                WorkspaceViews.Children.Add(host.Host);
                host.Activate(mainActive);
                host.SetInteractive(card == null);
                bridge = MountViewer(host, placement.Session);
                viewerHost = host; // An immediately rejected handle may already have completed.
                _ = ObserveRoot(target, host, bridge);
            }
            else
            {
                if (sidebarAnimation != null || instantCollapse != InstantCollapse.None) UpdateSidebar();
                host.Reveal(mainActive, card == null);
                viewerHost = host;
                bridge = host.Mounted!;
            }
            if (!await bridge.Ready || !Current() || bridge.Retiring) return;
            viewed = target;
            SyncNotifications();
            UpdatePaneName();
            // Give a ready neighbor focus before ShowTerminalTabs removes the focused
            // header. A later dispatcher turn can't distinguish XAML fallback from a user click.
            var focused = WorkspaceFocus();
            bool restore = focusOnReady is { } pending && pending.Token == token && pending.Marker == focused;
            focusOnReady = null;
            if (mainActive && card == null && picker == null && (restore || focus switch {
                HandoffFocus.FromPane => focused == expectedFocus,
                HandoffFocus.FromSelection => focused == expectedFocus || focused is null || focused == TerminalTabs.SelectedItem ||
                    focused is AgentRow row && row.SessionId == target,
                _ => false
            }))
                host.Focus();
        }
        catch (Exception)
        {
            if (!Current()) return;
            if (viewed == target) { ShowStatus("Could not focus the terminal."); return; }
            Apply(selection.ViewerHostingFailed(token,
                "Could not host the terminal. Check the native helper and Windows App Runtime, then select a terminal again."));
            EvictRoot(target);
        }
    }

    PaneConnection MountViewer(ViewerHost host, TerminalSessionSnapshot terminal)
    {
        bool isLocal = shown.FindMachine(terminal.ExecutionMachineId)!.IsLocal;
        // Settle any transition started while waiting for settings or the outgoing renderer.
        if (sidebarAnimation != null || instantCollapse != InstantCollapse.None) UpdateSidebar();
        // TermControl requires native settings at construction. Give the same snapshot to the
        // connection before Start, so its initial blink precedes the program's first DATA.
        var initial = terminalOptions.Current;
        var bridge = new PaneConnection(multiplexer!, terminal.Id, initial);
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
    async Task ObserveRoot(TerminalSessionId target, ViewerHost host, PaneConnection bridge)
    {
        await Task.Yield(); // A synchronous rejection must not re-enter Apply while mounting.
        var end = await bridge.Completion;
        if (closing || !roots.TryGetValue(target, out var current) || current != host) return;
        // Warm roots can acquire a new token on every reveal. Only the displayed host owns it.
        if (host == viewerHost)
            Apply(selection.AttachmentEnded(activeToken, end, mainActive && FocusedViewer() == bridge));
        EvictRoot(target);
    }

    void EvictRoots(MultiplexerSnapshot snapshot)
    {
        foreach (var target in roots.Keys.ToArray())
            if (target != requested && snapshot.FindPlacement(target) == null) EvictRoot(target);
    }

    async void EvictRoot(TerminalSessionId target)
    {
        if (!roots.Remove(target, out var host)) return;
        var stopping = host.DismissAsync();
        retiringViews.Add(target, stopping);
        await stopping;
        retiringViews.Remove(target);
        WorkspaceViews.Children.Remove(host.Host);
    }

    async Task FinishRetiredPane(PaneConnection retiring, ViewerToken token, bool focused)
    {
        await Task.Yield(); // Finish publishing the empty strip even if CLOSE already arrived.
        var end = await retiring.Completion;
        if (!closing && Connected && token == activeToken)
            Apply(selection.AttachmentEnded(token, end, focused));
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
