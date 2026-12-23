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
    (TerminalViewToken Token, object? Marker)? focusOnReady;
    TerminalSessionId? requested;
    readonly Dictionary<TerminalSessionId, TerminalViewHost> paneViewHosts = [];
    readonly Dictionary<TerminalSessionId, Task> retiringViews = [];
    TerminalViewHost? terminalViewHost;
    object? releasedPaneFocus; // Where XAML put focus when it hid the focused terminal.
    TerminalViewToken activeToken;

    object? WindowFocusMarker() => TerminalViewHost.SafeFocusMarker(terminalViewHost?.Host ?? PaneHost);

    void ApplyLiveTerminalOptions(TerminalOptions next)
    {
        if (closing) return;
        const string failure = "Could not apply the appearance to this terminal.";
        bool failed = false, changed = false;
        void Apply(TerminalViewHost? host)
        {
            try { changed |= host?.ApplyOptions(next) == true; }
            catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { failed = true; }
        }
        foreach (var host in paneViewHosts.Values) Apply(host);
        Apply(cardView);
        if (failed) ShowStatus(failure);
        else if (changed && Status.Text == failure) ShowStatus();
    }

    void ApplyTerminalView(TerminalViewTransition change, out bool captureCloseFocus)
    {
        captureCloseFocus = false;
        switch (change)
        {
            case TerminalViewTransition.Clear:
                activeToken = default;
                RequestTerminalView(null);
                break;
            // A removed pane can still receive trailing output. Once its stream
            // starts ending, unmount it but keep the token until the drain finishes.
            case TerminalViewTransition.Keep when requested is { } pane && shown.FindPlacement(pane) == null && terminalViewHost?.Mounted?.Retiring == true:
            case TerminalViewTransition.Release:
                var retiring = terminalViewHost?.Mounted;
                bool focused = mainActive && retiring != null && FocusedTerminalView() == retiring;
                var outgoing = requested;
                RequestTerminalView(null);
                if (outgoing is { } id) EvictPaneView(id);
                if (retiring != null) _ = FinishRetiredPane(retiring, activeToken, focused);
                break;
            case TerminalViewTransition.Select select:
                var focus = card == null ? select.Focus : HandoffFocus.None;
                if (focus == HandoffFocus.FromClose)
                {
                    var current = WindowFocusMarker();
                    if (current != null && current != closeFocus && current != releasedPaneFocus &&
                        !ReferenceEquals(current, terminalViewHost?.Host) && current != TerminalTabs.SelectedItem)
                        focus = HandoffFocus.None;
                }
                closeFocus = null;
                activeToken = select.Token;
                RequestTerminalView(select.Pane, focus, select.Renew);
                captureCloseFocus = focus == HandoffFocus.FromClose && viewed == null;
                break;
        }
    }

    void RequestTerminalView(TerminalSessionId? target, HandoffFocus focus = HandoffFocus.None, bool renew = false)
    {
        if (requested == null && target == null) return;
        requested = target;
        notifications?.SuspendWatch(); // Stop attributing turns to the outgoing pane before XAML moves focus or lays out its successor.
        if (terminalViewHost != null) releasedPaneFocus = terminalViewHost.Hide();
        terminalViewHost = null;
        viewed = null;
        AutomationProperties.SetName(PaneHost, "");
        if (target is not { } id || !Connected)
        {
            SyncNotifications();
            return;
        }
        // A drop and reconnect can share a repaint. The same pane then needs a fresh attachment.
        if (renew) EvictPaneView(id);
        ShowStatus(windowNotice.Text ?? "", windowNotice.Scope);
        // Both visibility changes for a warm switch belong to this XAML turn.
        _ = ShowPane(id, activeToken, focus);
        if (viewed == null) SyncNotifications();
    }

    async Task ShowPane(TerminalSessionId target, TerminalViewToken token, HandoffFocus focus)
    {
        bool Current() => !closing && Connected && activeToken == token && requested == target;
        try
        {
            var expectedFocus = releasedPaneFocus;
            releasedPaneFocus = null;
            if (paneViewHosts.TryGetValue(target, out var host) && host.Mounted?.Retiring != false)
            {
                EvictPaneView(target);
                host = null;
            }
            // A warm close can focus synchronously. For a cold close, Apply records XAML's
            // replacement focus before yielding to user input, never after this await.
            if (focus == HandoffFocus.FromClose)
                focus = host == null ? HandoffFocus.None : HandoffFocus.FromSelection;
            if (host == null) await Task.Yield();
            if (!Current()) return;
            if (focus == HandoffFocus.FromSelection) expectedFocus = WindowFocusMarker();
            PaneConnection bridge;
            if (host == null)
            {
                if (loadingSettings != null) await loadingSettings;
                if (retiringViews.TryGetValue(target, out var closingView)) await closingView;
                if (!Current()) return;
                if (shown.FindPlacement(target) is not { } placement || placement.Space.Id != SelectedSpace?.Id)
                {
                    Apply(selection.TerminalViewHostingFailed(token, "That terminal or space is no longer available. Choose a live terminal."));
                    return;
                }
                host = new(new Border());
                paneViewHosts.Add(target, host);
                PaneViews.Children.Add(host.Host);
                host.Activate(mainActive);
                host.SetInteractive(card == null);
                bridge = MountTerminalView(host, placement.Session);
                terminalViewHost = host; // An immediately rejected handle may already have completed.
                _ = ObservePane(target, host, bridge);
            }
            else
            {
                if (sidebarAnimation != null || instantCollapse != InstantCollapse.None) UpdateSidebar();
                host.Reveal(mainActive, card == null);
                terminalViewHost = host;
                bridge = host.Mounted!;
            }
            if (!await bridge.Ready || !Current() || bridge.Retiring) return;
            viewed = target;
            SyncNotifications();
            UpdatePaneName(shown);
            // Give a ready neighbor focus before ShowTerminalTabs removes the focused
            // header. A later dispatcher turn can't distinguish XAML fallback from a user click.
            var focused = WindowFocusMarker();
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
            Apply(selection.TerminalViewHostingFailed(token,
                "Could not host the terminal. Check the native helper and Windows App Runtime, then select a terminal again."));
            EvictPaneView(target);
        }
    }

    PaneConnection MountTerminalView(TerminalViewHost host, TerminalSessionSnapshot terminal)
    {
        bool isLocal = shown.FindMachine(terminal.ExecutionMachineId)!.IsLocal;
        // Settle any transition started while waiting for settings or the outgoing renderer.
        if (sidebarAnimation != null || instantCollapse != InstantCollapse.None) UpdateSidebar();
        // TermControl requires native settings at construction. Give the same snapshot to the
        // connection before Start, so its initial blink precedes the program's first output.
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
    async Task ObservePane(TerminalSessionId target, TerminalViewHost host, PaneConnection bridge)
    {
        await Task.Yield(); // A synchronous rejection must not re-enter Apply while mounting.
        var end = await bridge.Completion;
        if (closing || !paneViewHosts.TryGetValue(target, out var current) || current != host) return;
        // Warm terminal views can acquire a new token on every reveal. Only the displayed host owns it.
        if (host == terminalViewHost)
            Apply(selection.AttachmentEnded(activeToken, end, mainActive && FocusedTerminalView() == bridge));
        EvictPaneView(target);
    }

    void EvictPaneViews(MultiplexerSnapshot snapshot)
    {
        foreach (var target in paneViewHosts.Keys.ToArray())
            if (target != requested && snapshot.FindPlacement(target) == null) EvictPaneView(target);
    }

    async void EvictPaneView(TerminalSessionId target)
    {
        if (!paneViewHosts.Remove(target, out var host)) return;
        var stopping = host.DismissAsync();
        retiringViews.Add(target, stopping);
        await stopping;
        retiringViews.Remove(target);
        PaneViews.Children.Remove(host.Host);
    }

    async Task FinishRetiredPane(PaneConnection retiring, TerminalViewToken token, bool focused)
    {
        await Task.Yield(); // Finish publishing the empty strip even if the attachment already ended.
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

    PaneConnection? FocusedTerminalView()
    {
        var view = cardView ?? terminalViewHost;
        return !closing && view?.Mounted != null && view.HasKeyboardFocus() ? view.Mounted : null;
    }

    void RestorePaneFocus(PaneConnection? captured)
    {
        var view = cardView ?? terminalViewHost;
        if (closing || captured == null || view == null || captured != view.Mounted) return;
        try { view.Focus(); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}
