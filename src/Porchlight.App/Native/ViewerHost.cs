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
    static extern int MountViewerWithClipboardText(nint host, ulong hwnd, nint settings, nint connection, nint copy, nint paste);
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
        public void Apply(TerminalOptionsStep step)
        {
            switch (step.Kind)
            {
                case TerminalOptionsStepKind.ReloadSettings: owner.ApplySettings(new ControlSettings(step.Options)); break;
                case TerminalOptionsStepKind.SetCursorBlink: connection.SetCursorBlink(step.Options.BlinkEnabled); break;
                default: throw new ArgumentOutOfRangeException(nameof(step));
            }
        }
    }

    internal TerminalOptionsSession Mount(ulong hwnd, TerminalOptions initial, PaneConnection connection,
        TypedEventHandler<object, string> copy, TypedEventHandler<object, TypedEventHandler<object, string>> paste)
    {
        var settings = new ControlSettings(initial);
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var nativeSettings = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        using var output = MarshalInterface<ITerminalConnection>.CreateMarshaler(connection);
        using var onCopy = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(copy);
        using var onPaste = ABI.Windows.Foundation.TypedEventHandler<object, TypedEventHandler<object, string>>.CreateMarshaler(paste);
        Marshal.ThrowExceptionForHR(MountViewerWithClipboardText(
            parent.ThisPtr, hwnd, nativeSettings.ThisPtr, output.ThisPtr, onCopy.ThisPtr, onPaste.ThisPtr));
        return new TerminalOptionsSession(new LiveTarget(this, connection), TerminalOptionsDispatchMode.Live, initial);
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
    internal bool HasKeyboardFocus() => ReferenceEquals(FocusMarker(), host);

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
