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
    const string Library = "Porchlight.NativeFeatures.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int MountViewerWithClipboardText(nint host, ulong hwnd, nint settings, nint connection, nint copy, nint paste);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int ApplyViewerSettings(nint host, nint settings);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int RefreshViewerFont(nint host, [MarshalAs(UnmanagedType.U1)] bool resetZoom);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int RefreshHostedScrollbar(nint host);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int FocusViewer(nint host);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetViewerSurface(nint host, out nint surface);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetViewerFocusMarker(nint host, out nint marker);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int CloseViewer(nint host);

    sealed class LiveTarget(ViewerHost owner, PaneConnection connection, ControlSettings installed) : ITerminalAppearanceTarget
    {
        public void Apply(AppearanceStep step)
        {
            switch (step.Kind)
            {
                case AppearanceStepKind.ReloadSettings:
                {
                    // A scheme, cursor, or intense-text-style change updates renderer defaults via UpdateControlSettings,
                    // which also applies ScrollState natively via TermControl::_ApplyUISettings.
                    var nextSettings = new ControlSettings(step.Next);
                    owner.ApplySettings(nextSettings); // No distinct unfocused appearance.
                    installed = nextSettings;
                    break;
                }
                case AppearanceStepKind.RefreshFont:
                    // A font-only refresh leaves program colors/cursor alone, and keeps zoom unless size changed.
                    installed.SetFont(step.Next);
                    try { owner.RefreshFont(resetZoom: step.ResetZoom); }
                    catch { installed.SetFont(step.Previous!); throw; }
                    break;
                case AppearanceStepKind.RefreshScrollbar:
                    // Mirror TermControl::_ApplyUISettings in place without resetting program colors, cursor, blink, or zoom.
                    installed.SetScrollbar(step.Next);
                    try { owner.RefreshScrollbar(); }
                    catch { installed.SetScrollbar(step.Previous!); throw; }
                    break;
                case AppearanceStepKind.SetCursorBlink:
                    // Explicit blink is renderer-local, not part of IControlSettings.
                    connection.SetCursorBlink(step.Next.Blink!.Value);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported live appearance step: {step.Kind}.");
            }
        }
    }

    internal TerminalAppearanceSession Mount(ulong hwnd, TerminalAppearance initial, PaneConnection connection,
        TypedEventHandler<object, string> copy, TypedEventHandler<object, TypedEventHandler<object, string>> paste)
    {
        var settings = new ControlSettings(initial);
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var appearance = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        using var output = MarshalInterface<ITerminalConnection>.CreateMarshaler(connection);
        using var onCopy = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(copy);
        using var onPaste = ABI.Windows.Foundation.TypedEventHandler<object, TypedEventHandler<object, string>>.CreateMarshaler(paste);
        Marshal.ThrowExceptionForHR(MountViewerWithClipboardText(
            parent.ThisPtr, hwnd, appearance.ThisPtr, output.ThisPtr, onCopy.ThisPtr, onPaste.ThisPtr));
        return new TerminalAppearanceSession(new LiveTarget(this, connection, settings), initial, AppearanceDispatchMode.Incremental);
    }

    void ApplySettings(IControlSettings settings)
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var appearance = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        Marshal.ThrowExceptionForHR(ApplyViewerSettings(parent.ThisPtr, appearance.ThisPtr));
    }

    void RefreshFont(bool resetZoom)
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(RefreshViewerFont(parent.ThisPtr, resetZoom));
    }

    void RefreshScrollbar()
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(RefreshHostedScrollbar(parent.ThisPtr));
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

    internal object? FocusMarker()
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        int hr = GetViewerFocusMarker(parent.ThisPtr, out var value);
        Marshal.ThrowExceptionForHR(hr);
        // S_FALSE: another terminal has focus. It must match neither null nor any previous snapshot.
        return hr == 1 ? new object() : TakeObject(value);
    }

    internal void Close()
    {
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(CloseViewer(parent.ThisPtr));
    }
}
