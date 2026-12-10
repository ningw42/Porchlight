using System.Runtime.InteropServices;

namespace Porchlight.App;

// Shared managed boundary for Porchlight.NativeFeatures.dll terminal hosts.
internal static class TerminalHost
{
    internal const string Library = "Porchlight.NativeFeatures.dll";

    internal static bool IsNativeFailure(Exception ex) =>
        ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;
}
