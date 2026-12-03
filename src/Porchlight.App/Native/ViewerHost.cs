using System.Runtime.InteropServices;
using Microsoft.Terminal.Control;
using Microsoft.Terminal.TerminalConnection;
using Microsoft.UI.Xaml.Controls;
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
    static extern int RefreshViewerScrollbar(nint host);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int FocusViewer(nint host);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetViewerSurface(nint host, out nint surface);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int GetViewerFocusMarker(nint host, out nint marker);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(Library, ExactSpelling = true)]
    static extern int CloseViewer(nint host);

    MountedViewer? activeMount;

    internal sealed class MountedViewer(ViewerHost owner, PaneConnection connection, TerminalAppearance initial, ControlSettings settings)
    {
        TerminalAppearance applied = initial;
        ControlSettings installed = settings;
        bool scrollbarSyncPending;
        bool revoked;

        internal void Revoke() => revoked = true;

        internal bool Apply(TerminalAppearance next)
        {
            if (revoked) return false;
            var (prevFont, prevScheme, prevCursor, prevBlink, prevScrollbar) = applied;
            var (nextFont, nextScheme, nextCursor, nextBlink, nextScrollbar) = next;

            bool fontChanged = nextFont != prevFont;
            bool schemeChanged = nextScheme != prevScheme;
            bool cursorChanged = nextCursor != prevCursor;
            bool blinkChanged = nextBlink != prevBlink;
            bool scrollbarChanged = nextScrollbar != prevScrollbar;

            if (!fontChanged && !schemeChanged && !cursorChanged && !blinkChanged && !scrollbarChanged && !scrollbarSyncPending)
                return false;

            bool fullApplyRequired =
                schemeChanged ||
                cursorChanged ||
                (fontChanged && (
                    nextFont.CellHeight != prevFont.CellHeight ||
                    nextFont.CellWidth != prevFont.CellWidth ||
                    nextFont.BuiltinGlyphs != prevFont.BuiltinGlyphs ||
                    nextFont.ColorGlyphs != prevFont.ColorGlyphs));

            if (fullApplyRequired)
            {
                // A scheme change must also seed the renderer defaults used by OSC color resets.
                var nextSettings = next.CreateSettings();
                owner.ApplySettings(nextSettings); // No distinct unfocused appearance.
                installed = nextSettings;
                if (nextBlink is bool blink && (schemeChanged || blinkChanged))
                    connection.SetCursorBlink(blink); // Explicit blink is renderer-local, not part of IControlSettings.
                applied = new(nextFont, nextScheme, nextCursor, nextBlink, prevScrollbar);
            }
            else
            {
                if (fontChanged)
                {
                    // A font-only refresh leaves program colors/cursor alone, and keeps zoom unless size changed.
                    installed.SetFont(next);
                    try
                    {
                        owner.RefreshFont(resetZoom: nextFont.Size != prevFont.Size);
                    }
                    catch
                    {
                        installed.SetFont(applied);
                        throw;
                    }
                }
                if (nextBlink is bool blink && blinkChanged)
                    connection.SetCursorBlink(blink);
                if (fontChanged || blinkChanged)
                    applied = new(nextFont, nextScheme, nextCursor, nextBlink, prevScrollbar);
            }

            if (scrollbarChanged || scrollbarSyncPending)
            {
                scrollbarSyncPending = true;
                installed.SetScrollbar(next);
                owner.RefreshScrollbar();
                scrollbarSyncPending = false;
                applied = next;
            }

            return true;
        }
    }

    internal MountedViewer Mount(ulong hwnd, TerminalAppearance initial, PaneConnection connection,
        TypedEventHandler<object, string> copy, TypedEventHandler<object, TypedEventHandler<object, string>> paste)
    {
        activeMount?.Revoke();
        activeMount = null;
        var settings = initial.CreateSettings();
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        using var appearance = MarshalInterface<IControlSettings>.CreateMarshaler(settings);
        using var output = MarshalInterface<ITerminalConnection>.CreateMarshaler(connection);
        using var onCopy = ABI.Windows.Foundation.TypedEventHandler<object, string>.CreateMarshaler(copy);
        using var onPaste = ABI.Windows.Foundation.TypedEventHandler<object, TypedEventHandler<object, string>>.CreateMarshaler(paste);
        Marshal.ThrowExceptionForHR(MountViewerWithClipboardText(parent.ThisPtr, hwnd, appearance.ThisPtr, output.ThisPtr, onCopy.ThisPtr, onPaste.ThisPtr));
        return activeMount = new(this, connection, initial, settings);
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
        Marshal.ThrowExceptionForHR(RefreshViewerScrollbar(parent.ThisPtr));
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
        activeMount?.Revoke();
        activeMount = null;
        using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
        Marshal.ThrowExceptionForHR(CloseViewer(parent.ThisPtr));
    }
}
