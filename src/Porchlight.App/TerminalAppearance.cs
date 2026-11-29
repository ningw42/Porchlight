using Microsoft.Terminal.Control;
using Microsoft.Terminal.Core;
using Porchlight.Core.Configuration;
using System.Runtime.InteropServices;

namespace Porchlight.App;

// A renderer request, not the state of the running program. Null blink leaves a newly
// attached program alone until the user actually chooses a blink mode in Settings.
internal sealed record TerminalAppearance(TerminalFont Font, TerminalScheme Scheme,
    CursorStyle Cursor = TerminalSettings.DefaultCursorShape, bool? Blink = null)
{
    // Null inherits the launch face verbatim. An explicit family list is still a choice
    // to restore in the picker even if it happens to spell the same list as the launch font.
    internal string? FamilyOverride { get; init; }
    internal string FontFace => FamilyOverride ?? Font.Face;
    internal bool BlinkEnabled => Blink ?? true;

    internal static bool IsNativeFailure(Exception ex) =>
        ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    internal TerminalSettings CreateSettings() => new(this);

    internal TerminalSettings UpdateControl(ViewerHost control, TerminalSettings installed, TerminalAppearance previous)
    {
        if (Scheme == previous.Scheme && Cursor == previous.Cursor)
        {
            if (Font == previous.Font && FontFace == previous.FontFace) return installed; // Blink or picker intent only.
            if (Font.CellHeight == previous.Font.CellHeight && Font.CellWidth == previous.Font.CellWidth &&
                Font.BuiltinGlyphs == previous.Font.BuiltinGlyphs && Font.ColorGlyphs == previous.Font.ColorGlyphs)
            {
                // A font-only refresh leaves program colors/cursor alone, and keeps zoom unless size changed.
                installed.SetFont(this);
                control.RefreshFont(resetZoom: Font.Size != previous.Font.Size);
                return installed;
            }
        }
        // A scheme change must also seed the renderer defaults used by OSC color resets.
        var settings = CreateSettings();
        control.ApplySettings(settings); // No distinct unfocused appearance.
        return settings;
    }
}

// Both renderers observe the same UI-thread snapshot, including system theme changes
// while the terminal editor is open. An edit always starts from the latest snapshot.
internal sealed class TerminalAppearanceState
{
    internal TerminalAppearance Current { get; private set; } = new(new(), BuiltInTerminalSchemes.Mocha);
    internal event Action<TerminalAppearance>? Changed;

    internal void Apply(TerminalAppearance next)
    {
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(next);
    }
}
