using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using WinRT;

namespace Porchlight.App;

// Shared managed boundary for Porchlight.NativeFeatures.dll terminal hosts.
internal static class TerminalHost
{
    internal const string Library = "Porchlight.NativeFeatures.dll";

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, ExactSpelling = true)]
    static extern int RefreshHostedScrollbar(nint host);

    internal static bool IsNativeFailure(Exception ex) =>
        ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    internal static void ApplyScrollbarStep(Border host, ControlSettings installed, AppearanceStep step)
    {
        // Mirror TermControl::_ApplyUISettings in place without resetting program colors, cursor, blink, or zoom.
        installed.SetScrollbar(step.Next);
        try
        {
            using var parent = MarshalInspectable<Border>.CreateMarshaler(host);
            Marshal.ThrowExceptionForHR(RefreshHostedScrollbar(parent.ThisPtr));
        }
        catch
        {
            installed.SetScrollbar(step.Previous!);
            throw;
        }
    }
}
