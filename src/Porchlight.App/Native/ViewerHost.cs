using System.Runtime.InteropServices;
using Microsoft.Terminal.Control;
using Microsoft.Terminal.TerminalConnection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Windows.Foundation;
using WinRT;

namespace Porchlight.App;

// Use the border as the owner. None of these operations creates a managed TermControl wrapper.
internal sealed class ViewerHost(Border host, double widthShare = 1)
{
    const string Library = TerminalHost.Library;
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int MountViewer(nint host, ulong hwnd, nint settings, nint connection, nint copy, nint paste, nint open);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int ApplyViewerSettings(nint host, nint settings);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int FocusViewer(nint host);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int SetViewerEnabled(nint host, int enabled);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetViewerSurface(nint host, out nint surface);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetViewerFocusMarker(nint host, out nint marker);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int CloseViewer(nint host);

    sealed class LiveTarget(ViewerHost owner, PaneConnection connection) : ITerminalOptionsTarget
    {
        public void ReloadSettings(TerminalOptions options) => owner.ApplySettings(new ControlSettings(options));
        public void SetCursorBlink(bool enabled) => connection.SetCursorBlink(enabled);
    }

    internal PaneConnection? Connection { get; private set; }
    internal TerminalOptionsSession? Settings { get; private set; }
    internal PaneConnection? Mounted => Settings != null ? Connection : null;
    internal bool AcceptsGestures(PaneConnection source) => Interactive && Mounted == source && !source.Completion.IsCompleted;
    internal bool Interactive { get; private set; } = true;
    bool active, inside;
    internal bool Focused => Interactive && active && inside;

    internal void Activate(bool value) { active = value; Connection?.Focus(Focused); }
    void GotFocus(object sender, RoutedEventArgs args) { inside = true; Connection?.Focus(Focused); }
    void LostFocus(object sender, RoutedEventArgs args) { inside = false; Connection?.Focus(false); }

    internal void SetInteractive(bool value)
    {
        Interactive = host.IsHitTestVisible = value;
        Connection?.SetCovered(!value);
        if (Settings == null) return;
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(SetViewerEnabled(parent.ThisPtr, value ? 1 : 0));
    }

    internal Task Retire()
    {
        Settings = null;
        return Connection?.CloseAsync() ?? Task.CompletedTask;
    }

    // The control stays parented until the last output callback returns.
    internal async Task DismissAsync()
    {
        var stopping = Retire();
        host.Visibility = Visibility.Collapsed;
        await stopping;
        if (Connection != null) CloseAndCaptureFocus();
    }

    internal void Mount(ulong hwnd, TerminalOptions initial, PaneConnection connection,
        TypedEventHandler<object, string> copy, TypedEventHandler<object, TypedEventHandler<object, string>> paste,
        TypedEventHandler<object, string> open)
    {
        Connection = connection;
        host.Visibility = Visibility.Visible;
        host.GotFocus += GotFocus;
        host.LostFocus += LostFocus;
        var settings = new ControlSettings(initial);
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var nativeSettings = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        using var output = MarshalInterface<ITerminalConnection>.CreateMarshaler(connection);
        using var onCopy = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(copy);
        using var onPaste = ABI.Windows.Foundation.TypedEventHandler<object, TypedEventHandler<object, string>>.CreateMarshaler(paste);
        using var onOpen = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(open);
        Marshal.ThrowExceptionForHR(MountViewer(
            parent.ThisPtr, hwnd, nativeSettings.ThisPtr, output.ThisPtr, onCopy.ThisPtr, onPaste.ThisPtr, onOpen.ThisPtr));
        Settings = new(new LiveTarget(this, connection), initial);
        if (!Interactive) SetInteractive(false);
    }

    void ApplySettings(IControlSettings settings)
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var nativeSettings = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        Marshal.ThrowExceptionForHR(ApplyViewerSettings(parent.ThisPtr, nativeSettings.ThisPtr));
    }

    internal void Focus()
    {
        if (!Interactive || Settings == null) return;
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(FocusViewer(parent.ThisPtr));
    }

    static object? TakeObject(nint value)
    {
        try { return MarshalInspectable<object>.FromAbi(value); }
        finally { MarshalInspectable<object>.DisposeAbi(value); }
    }

    // A swap chain has no resize/present fence. Keep its wide buffer until the
    // animated origin settles, or submit the wider size before an instant reveal.
    SwapChainPanel? heldSurface;

    internal void EndSidebarTransition()
    {
        heldSurface?.ClearValue(FrameworkElement.MinWidthProperty);
        heldSurface = null;
        host.Width = double.NaN;
        host.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    bool HoldDrawingSurface(double extraWidth)
    {
        if (Settings == null || Surface() is not { ActualWidth: > 0 } surface ||
            surface.ReadLocalValue(FrameworkElement.MinWidthProperty) != DependencyProperty.UnsetValue) return false;
        heldSurface = surface;
        surface.MinWidth = surface.ActualWidth + extraWidth * widthShare;
        return true;
    }

    internal bool StageCollapse(double extraWidth)
    {
        if (!HoldDrawingSurface(extraWidth)) return false;
        host.Width = host.ActualWidth;
        return true;
    }

    internal void Slide(bool open, double fullWidth)
    {
        // On expansion hold just the surface so the scrollbar still fits. On
        // collapse reveal the final-width grid from the left, clipping at the right.
        if (open && HoldDrawingSurface(0)) return;
        host.Width = fullWidth * widthShare;
        host.HorizontalAlignment = open ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    SwapChainPanel? Surface()
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(GetViewerSurface(parent.ThisPtr, out var value));
        return TakeObject(value) as SwapChainPanel;
    }

    // The native marker uses the host in place of its focused TermControl.
    internal bool HasKeyboardFocus() => ReferenceEquals(SafeFocusMarker(), host);

    internal object? SafeFocusMarker()
    {
        try { return FocusMarker(); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex)) { System.Diagnostics.Debug.WriteLine(ex); return new object(); }
    }

    internal object? FocusMarker()
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        int hr = GetViewerFocusMarker(parent.ThisPtr, out var value);
        Marshal.ThrowExceptionForHR(hr);
        // S_FALSE: another terminal has focus. It must match neither null nor any previous snapshot.
        return hr == 1 ? new object() : TakeObject(value);
    }

    // Only the focused outgoing pane can pass XAML's automatic focus fallback to its successor.
    // Focus inspection is best-effort; it must never prevent native teardown.
    internal object? CloseAndCaptureFocus()
    {
        EndSidebarTransition();
        host.GotFocus -= GotFocus;
        host.LostFocus -= LostFocus;
        Connection = null;
        inside = false;
        bool hadFocus = HasKeyboardFocus();
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(CloseViewer(parent.ThisPtr));
        return hadFocus ? SafeFocusMarker() : new object();
    }
}
