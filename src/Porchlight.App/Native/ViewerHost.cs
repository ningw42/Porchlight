using System.Runtime.InteropServices;
using Microsoft.Terminal.Control;
using Microsoft.Terminal.TerminalConnection;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Windows.Foundation;
using WinRT;

namespace Porchlight.App;

// Use the border as the owner. None of these operations creates a managed TermControl wrapper.
internal sealed class ViewerHost(Border host)
{
    const string Library = TerminalHost.Library;
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int MountViewer(nint host, ulong hwnd, nint settings, nint connection, nint copy, nint paste, nint open);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int ApplyViewerSettings(nint host, nint settings);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int FocusViewer(nint host);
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

    internal TerminalOptionsSession Mount(ulong hwnd, TerminalOptions initial, PaneConnection connection,
        TypedEventHandler<object, string> copy, TypedEventHandler<object, TypedEventHandler<object, string>> paste,
        TypedEventHandler<object, string> open)
    {
        var settings = new ControlSettings(initial);
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var nativeSettings = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        using var output = MarshalInterface<ITerminalConnection>.CreateMarshaler(connection);
        using var onCopy = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(copy);
        using var onPaste = ABI.Windows.Foundation.TypedEventHandler<object, TypedEventHandler<object, string>>.CreateMarshaler(paste);
        using var onOpen = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(open);
        Marshal.ThrowExceptionForHR(MountViewer(
            parent.ThisPtr, hwnd, nativeSettings.ThisPtr, output.ThisPtr, onCopy.ThisPtr, onPaste.ThisPtr, onOpen.ThisPtr));
        return new TerminalOptionsSession(new LiveTarget(this, connection), initial);
    }

    void ApplySettings(IControlSettings settings)
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var nativeSettings = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        Marshal.ThrowExceptionForHR(ApplyViewerSettings(parent.ThisPtr, nativeSettings.ThisPtr));
    }

    internal void Focus()
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(FocusViewer(parent.ThisPtr));
    }

    static object? TakeObject(nint value)
    {
        try { return MarshalInspectable<object>.FromAbi(value); }
        finally { MarshalInspectable<object>.DisposeAbi(value); }
    }

    internal SwapChainPanel? Surface()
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
        bool hadFocus = HasKeyboardFocus();
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(CloseViewer(parent.ThisPtr));
        return hadFocus ? SafeFocusMarker() : new object();
    }
}
