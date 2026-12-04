using Porchlight.Core.Configuration;
using System.Runtime.InteropServices;

namespace Porchlight.App;

// Both renderers observe the same UI-thread snapshot, including system theme changes
// while the terminal editor is open. An edit always starts from the latest snapshot.
internal sealed class TerminalAppearanceState
{
    internal TerminalAppearance Current { get; private set; } = TerminalAppearance.Default;
    internal event Action<TerminalAppearance>? Changed;

    internal static bool IsNativeFailure(Exception ex) =>
        ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    internal void Apply(TerminalAppearance next)
    {
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(next);
    }
}
