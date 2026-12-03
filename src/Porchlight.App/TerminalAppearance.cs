using Porchlight.Core.Configuration;
using System.Runtime.InteropServices;

namespace Porchlight.App;

// A renderer request, not the state of the running program. Null blink leaves a newly
// attached program alone until the user actually chooses a blink mode in Settings.
internal sealed record TerminalAppearance(
    TerminalFont Font,
    TerminalScheme Scheme,
    CursorShape Cursor,
    bool? Blink,
    ScrollbarVisibility Scrollbar)
{
    internal static TerminalAppearance Default { get; } = new(
        new(),
        BuiltInTerminalSchemes.Mocha,
        CursorShape.Vintage,
        null,
        ScrollbarVisibility.Visible);

    internal bool BlinkEnabled => Blink ?? true;

    internal static TerminalAppearance Resolve(SettingsCoordinator coordinator, bool isSystemLight) => new(
        coordinator.ResolvedFont,
        coordinator.ResolveScheme(isSystemLight),
        coordinator.CursorShape,
        coordinator.CursorBlink,
        coordinator.ScrollbarVisibility);

    internal static bool IsNativeFailure(Exception ex) =>
        ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    internal ControlSettings CreateSettings() => new(this);
}

// Both renderers observe the same UI-thread snapshot, including system theme changes
// while the terminal editor is open. An edit always starts from the latest snapshot.
internal sealed class TerminalAppearanceState
{
    internal TerminalAppearance Current { get; private set; } = TerminalAppearance.Default;
    internal event Action<TerminalAppearance>? Changed;

    internal void Apply(TerminalAppearance next)
    {
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(next);
    }
}
