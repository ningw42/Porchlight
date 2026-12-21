using System.Runtime.InteropServices;
using Microsoft.Terminal.Control;
using Microsoft.Terminal.TerminalConnection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;
using Windows.Foundation;
using WinRT;

namespace Porchlight.App;

// Use the border as the owner. None of these operations creates a managed TermControl wrapper.
internal sealed class TerminalViewHost(Border host, double widthShare = 1)
{
    const string Library = TerminalHost.Library;
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int MountTerminalView(nint host, ulong hwnd, nint settings, nint connection,
        nint copy, nint paste, nint open, nint focus, nint measureCell, nint zoom, out nint subscriptions);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int ApplyTerminalViewSettings(nint host, nint settings);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int FocusTerminalView(nint host);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int SetTerminalViewEnabled(nint host, int enabled);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetTerminalViewSwapChainPanel(nint host, out nint panel);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetTerminalViewFocusMarker(nint host, out nint marker);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int CloseTerminalView(nint host, nint subscriptions);

    sealed class LiveTarget(TerminalViewHost owner, PaneConnection connection) : ITerminalOptionsTarget
    {
        public void ReloadSettings(TerminalOptions options) => owner.ApplySettings(options);
        public void SetCursorBlink(bool enabled) => connection.SetCursorBlink(enabled);
        public void UpdateDisplay(TerminalDisplay display) => connection.UpdateDisplay(display);
    }

    PaneConnection? connection;
    TerminalOptionsSession? settings;
    nint subscriptions;
    decimal configuredPoints, zoomedPoints;
    bool interactive = true, active, inside;
    internal PaneConnection? Mounted => settings != null ? connection : null;
    volatile bool focused; // Program clipboard writes originate on the output thread.
    internal bool Focused => focused;
    internal Border Host => host;
    internal bool AcceptsGestures(PaneConnection source) => interactive && Mounted == source && !source.Retiring;
    internal bool ApplyOptions(TerminalOptions next) => settings?.Apply(next) == true;

    void UpdateFocus()
    {
        focused = interactive && active && inside;
        Mounted?.Focus(focused);
    }
    internal void Activate(bool value) { active = value; UpdateFocus(); }
    void FocusChanged(object sender, bool value) { inside = value; UpdateFocus(); }

    internal object? Hide()
    {
        bool hadFocus = HasKeyboardFocus();
        Mounted?.SetHidden(true);
        SetInteractive(false);
        host.Visibility = Visibility.Collapsed;
        EndSidebarTransition();
        return hadFocus ? SafeFocusMarker() : new object();
    }

    internal void Reveal(bool windowActive, bool uncovered)
    {
        active = windowActive;
        host.Visibility = Visibility.Visible;
        SetInteractive(uncovered);
        host.UpdateLayout();
        Mounted?.SetHidden(false);
    }

    internal void SetInteractive(bool value)
    {
        interactive = host.IsHitTestVisible = value;
        focused = interactive && active && inside;
        if (Mounted is not { } bridge) return;
        bridge.SetCovered(!value);
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(SetTerminalViewEnabled(parent.ThisPtr, value ? 1 : 0));
    }

    // The control stays parented until the last output callback returns.
    internal async Task DismissAsync()
    {
        focused = false;
        settings = null;
        var stopping = connection?.CloseAsync() ?? Task.CompletedTask;
        host.Visibility = Visibility.Collapsed;
        await stopping;
        // CloseTerminalView can report a failure even after releasing the control. Do not
        // fault the task the next mount and window shutdown both need to join.
        try { Close(); }
        catch (Exception cleanup) { System.Diagnostics.Debug.WriteLine(cleanup); }
    }

    internal void Mount(ulong hwnd, TerminalOptions initial, PaneConnection bridge,
        TypedEventHandler<object, string> copy, TypedEventHandler<object, TypedEventHandler<object, string>> paste,
        TypedEventHandler<object, string> open)
    {
        host.Visibility = Visibility.Visible;
        var controlSettings = new ControlSettings(initial);
        SetFontSize(initial.Font.Size);
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var nativeSettings = MarshalInterface<IControlSettings>.CreateMarshaler(controlSettings);
        using var output = MarshalInterface<ITerminalConnection>.CreateMarshaler(bridge);
        using var onCopy = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(copy);
        using var onPaste = ABI.Windows.Foundation.TypedEventHandler<object, TypedEventHandler<object, string>>.CreateMarshaler(paste);
        using var onOpen = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(open);
        using var onFocus = ABI.Windows.Foundation.TypedEventHandler<object, bool>.CreateMarshaler(FocusChanged);
        var session = new TerminalOptionsSession(new LiveTarget(this, bridge), initial);
        using var measure = ABI.Windows.Foundation.TypedEventHandler<int, int>.CreateMarshaler(session.MeasureCell);
        using var zoom = ABI.Windows.Foundation.TypedEventHandler<object, int>.CreateMarshaler((_, step) => TrackZoom(step));
        Marshal.ThrowExceptionForHR(MountTerminalView(parent.ThisPtr, hwnd, nativeSettings.ThisPtr, output.ThisPtr,
            onCopy.ThisPtr, onPaste.ThisPtr, onOpen.ThisPtr, onFocus.ThisPtr, measure.ThisPtr, zoom.ThisPtr, out subscriptions));
        connection = bridge;
        settings = session;
        if (!interactive) SetInteractive(false);
    }

    void SetFontSize(decimal points)
    {
        configuredPoints = points;
        zoomedPoints = Math.Max(1, points);
    }

    // The native zoom gesture steps by one point; physical pixels still come only from the renderer.
    internal void TrackZoom(int step) => zoomedPoints = Math.Max(1, zoomedPoints + step);

    void ApplySettings(TerminalOptions options)
    {
        // UpdateControlSettings reapplies the font even on a cursor-only edit.
        decimal points = options.Font.Size;
        if (points == configuredPoints && points != zoomedPoints)
            options = options with { Font = options.Font with { Size = zoomedPoints } };
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var nativeSettings = MarshalInterface<IControlSettings>.CreateMarshaler(new ControlSettings(options));
        Marshal.ThrowExceptionForHR(ApplyTerminalViewSettings(parent.ThisPtr, nativeSettings.ThisPtr));
        if (points != configuredPoints) SetFontSize(points);
    }

    internal void Focus()
    {
        if (!interactive || Mounted == null) return;
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(FocusTerminalView(parent.ThisPtr));
    }

    static object? TakeObject(nint value)
    {
        try { return MarshalInspectable<object>.FromAbi(value); }
        finally { MarshalInspectable<object>.DisposeAbi(value); }
    }

    // A swap chain has no resize/present fence. Keep its wide buffer until the
    // animated origin settles, or submit the wider size before an instant reveal.
    SwapChainPanel? heldPanel;

    internal void EndSidebarTransition()
    {
        heldPanel?.ClearValue(FrameworkElement.MinWidthProperty);
        heldPanel = null;
        host.Width = double.NaN;
        host.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    bool HoldSwapChainPanel(double extraWidth)
    {
        if (Mounted == null || FindSwapChainPanel() is not { ActualWidth: > 0 } panel ||
            panel.ReadLocalValue(FrameworkElement.MinWidthProperty) != DependencyProperty.UnsetValue) return false;
        heldPanel = panel;
        panel.MinWidth = panel.ActualWidth + extraWidth * widthShare;
        return true;
    }

    internal bool StageCollapse(double extraWidth)
    {
        if (!HoldSwapChainPanel(extraWidth)) return false;
        host.Width = host.ActualWidth;
        return true;
    }

    internal void Slide(bool open, double fullWidth, Thickness border = default)
    {
        // On expansion hold just the panel so the scrollbar still fits. On
        // collapse reveal the final-width grid from the left, clipping at the right.
        if (open && HoldSwapChainPanel(0)) return;
        // A card's 88% includes its stroke. Staging the outer width on the
        // inner host can add a column that disappears as the animation ends.
        host.Width = Math.Max(0, fullWidth * widthShare - border.Left - border.Right);
        host.HorizontalAlignment = open ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    SwapChainPanel? FindSwapChainPanel()
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(GetTerminalViewSwapChainPanel(parent.ThisPtr, out var value));
        return TakeObject(value) as SwapChainPanel;
    }

    // The native marker uses the host in place of its focused TermControl.
    internal bool HasKeyboardFocus() => ReferenceEquals(SafeFocusMarker(), host);

    internal object? SafeFocusMarker() => SafeFocusMarker(host);

    internal static object? SafeFocusMarker(Border border)
    {
        try { return FocusMarker(border); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); return new object(); }
    }

    static object? FocusMarker(Border border)
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(border);
        int hr = GetTerminalViewFocusMarker(parent.ThisPtr, out var value);
        Marshal.ThrowExceptionForHR(hr);
        // S_FALSE: another terminal has focus. It must match neither null nor any previous snapshot.
        return hr == 1 ? new object() : TakeObject(value);
    }

    void Close()
    {
        if (connection == null) return;
        connection = null;
        inside = false;
        try { EndSidebarTransition(); }
        finally
        {
            using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
            Marshal.ThrowExceptionForHR(CloseTerminalView(parent.ThisPtr, subscriptions));
        }
    }
}
