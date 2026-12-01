using Porchlight.Core.Configuration;
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Porchlight.App;

// A renderer request, not the state of the running program. Null blink leaves a newly
// attached program alone until the user actually chooses a blink mode in Settings.
internal sealed record TerminalAppearance(TerminalFont Font, TerminalScheme Scheme,
    CursorShape Cursor = CursorShape.Vintage, bool? Blink = null)
{
    readonly ImmutableArray<string>? fontFamilies;

    // Null inherits Font.Face verbatim; explicit families are formatted only at ControlSettings.
    internal ImmutableArray<string>? FontFamilies
    {
        get => fontFamilies;
        init => fontFamilies = value is { IsDefault: false, Length: > 0 } families ? families : null;
    }

    internal bool BlinkEnabled => Blink ?? true;

    public bool Equals(TerminalAppearance? other) =>
        other is not null &&
        Font == other.Font &&
        Scheme == other.Scheme &&
        Cursor == other.Cursor &&
        Blink == other.Blink &&
        FamiliesEqual(fontFamilies, other.fontFamilies);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Font);
        hash.Add(Scheme);
        hash.Add(Cursor);
        hash.Add(Blink);
        if (fontFamilies is { } families)
        {
            hash.Add(families.Length);
            foreach (var family in families) hash.Add(family, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    static bool FamiliesEqual(ImmutableArray<string>? left, ImmutableArray<string>? right)
    {
        if (left is null && right is null) return true;
        if (left is null || right is null) return false;
        return left.Value.AsSpan().SequenceEqual(right.Value.AsSpan(), StringComparer.Ordinal);
    }

    internal static bool IsNativeFailure(Exception ex) =>
        ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    internal ControlSettings CreateSettings() => new(this);

    internal ControlSettings UpdateControl(ViewerHost control, ControlSettings installed, TerminalAppearance previous)
    {
        if (Scheme == previous.Scheme && Cursor == previous.Cursor)
        {
            if (Font == previous.Font && FamiliesEqual(fontFamilies, previous.fontFamilies)) return installed; // Blink only.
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
