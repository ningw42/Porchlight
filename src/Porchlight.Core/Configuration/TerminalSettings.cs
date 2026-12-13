using System.Collections.Immutable;
using Tomlyn.Model;

namespace Porchlight.Core.Configuration;

public enum CursorShape
{
    Vintage,
    Bar,
    Underscore,
    FilledBox,
    EmptyBox
}

public enum ScrollbarVisibility
{
    Visible,
    Hidden,
    Always
}

public enum IntenseTextStyle
{
    None,
    Bold,
    Bright,
    All
}

public sealed record TerminalSettings
{
    public const decimal MaxFontSize = 128m;
    public static ImmutableDictionary<string, uint> EmptyFeatures { get; } =
        ImmutableDictionary<string, uint>.Empty.WithComparers(StringComparer.Ordinal);

    readonly ImmutableArray<string>? fontFamilies;
    readonly ImmutableDictionary<string, uint> fontFeatures = EmptyFeatures;

    public ImmutableArray<string>? FontFamilies
    {
        get => fontFamilies;
        init => fontFamilies = value is { IsDefault: false, Length: > 0 } families ? families : null;
    }

    public decimal? FontSize { get; init; }

    public ImmutableDictionary<string, uint> FontFeatures
    {
        get => fontFeatures;
        init => fontFeatures = value is null ? EmptyFeatures
            : ReferenceEquals(value.KeyComparer, StringComparer.Ordinal) ? value
            : value.WithComparers(StringComparer.Ordinal);
    }

    public CursorShape CursorShape { get; init; } = CursorShape.Vintage;
    public bool? CursorBlink { get; init; }
    public ScrollbarVisibility ScrollbarVisibility { get; init; } = ScrollbarVisibility.Visible;
    public IntenseTextStyle IntenseTextStyle { get; init; } = IntenseTextStyle.Bright;
    public bool CopyOnSelection { get; init; }
    public bool AllowOsc52ClipboardWrite { get; init; }

    public static SettingsSection<TerminalSettings> Section { get; } = new("terminal", Decode, Encode);

    public static bool TryParseScrollbarVisibility(string? text, out ScrollbarVisibility visibility)
    {
        switch (text)
        {
            case "Visible": visibility = ScrollbarVisibility.Visible; return true;
            case "Hidden": visibility = ScrollbarVisibility.Hidden; return true;
            case "Always": visibility = ScrollbarVisibility.Always; return true;
            default: visibility = default; return false;
        }
    }

    public bool Equals(TerminalSettings? other) =>
        other is not null &&
        FontFamilyList.SequenceEqual(fontFamilies, other.fontFamilies) &&
        FontSize == other.FontSize &&
        TerminalFont.MapsEqual(fontFeatures, other.fontFeatures) &&
        CursorShape == other.CursorShape &&
        CursorBlink == other.CursorBlink &&
        ScrollbarVisibility == other.ScrollbarVisibility &&
        IntenseTextStyle == other.IntenseTextStyle &&
        CopyOnSelection == other.CopyOnSelection &&
        AllowOsc52ClipboardWrite == other.AllowOsc52ClipboardWrite;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        if (fontFamilies is { } families) hash.Add(FontFamilyList.SequenceHashCode(families));
        hash.Add(FontSize);
        hash.Add(TerminalFont.MapHashCode(fontFeatures));
        hash.Add(CursorShape);
        hash.Add(CursorBlink);
        hash.Add(ScrollbarVisibility);
        hash.Add(IntenseTextStyle);
        hash.Add(CopyOnSelection);
        hash.Add(AllowOsc52ClipboardWrite);
        return hash.ToHashCode();
    }

    const string IntenseTextStyleError = "terminal.intense_text_style must be \"none\", \"bold\", \"bright\", or \"all\".";
    static readonly (IntenseTextStyle Style, string Wire)[] IntenseTextStyleMap = [
        (IntenseTextStyle.None, "none"),
        (IntenseTextStyle.Bold, "bold"),
        (IntenseTextStyle.Bright, "bright"),
        (IntenseTextStyle.All, "all")
    ];

    static IntenseTextStyle DecodeIntenseTextStyle(object raw)
    {
        if (raw is string text)
            foreach (var (style, wire) in IntenseTextStyleMap)
                if (string.Equals(text, wire, StringComparison.Ordinal))
                    return style;
        throw new FormatException(IntenseTextStyleError);
    }

    static string EncodeIntenseTextStyle(IntenseTextStyle style)
    {
        foreach (var (candidate, wire) in IntenseTextStyleMap)
            if (candidate == style)
                return wire;
        throw new FormatException(IntenseTextStyleError);
    }

    static ImmutableArray<string>? ValidateFontFamilies(IEnumerable<string> families)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in families)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new FormatException("terminal.font_families entries must be non-empty strings.");
            if (!seen.Add(name))
                throw new FormatException($"terminal.font_families contains duplicate family '{name}'.");
            builder.Add(name);
        }
        return builder.Count == 0 ? null : builder.ToImmutable();
    }

    static decimal ValidateFontSize(decimal size) =>
        size > 0m && size <= MaxFontSize
            ? size
            : throw new FormatException("terminal.font_size must be a finite number in (0, 128].");

    static void ValidateFeature(string tag, uint value)
    {
        if (!TerminalFont.IsValidOpenTypeTag(tag))
            throw new FormatException($"terminal.font_features.{tag} must be a four-character printable ASCII tag.");
        if (value > ushort.MaxValue)
            throw new FormatException($"terminal.font_features.{tag} must be an integer in 0..{ushort.MaxValue}.");
    }

    static bool? ReadBoolean(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out var raw)) return null;
        return raw is bool value ? value : throw new FormatException($"terminal.{key} must be a boolean.");
    }

    static TerminalSettings Decode(TomlTable table)
    {
        ImmutableArray<string>? families = null;
        if (table.TryGetValue("font_families", out var rawFamilies))
        {
            if (rawFamilies is not TomlArray array)
                throw new FormatException("terminal.font_families must be an array of font family names.");
            if (array.Count > 0)
            {
                var names = new string[array.Count];
                for (int i = 0; i < array.Count; i++)
                {
                    if (array[i] is not string name)
                        throw new FormatException("terminal.font_families entries must be non-empty strings.");
                    names[i] = name;
                }
                families = ValidateFontFamilies(names);
            }
        }

        decimal? fontSize = null;
        if (table.TryGetValue("font_size", out var rawSize))
        {
            decimal parsed = rawSize switch {
                long l => l,
                double d when double.IsFinite(d) && d > 0 && d <= (double)MaxFontSize => (decimal)d,
                _ => throw new FormatException("terminal.font_size must be a finite number in (0, 128].")
            };
            fontSize = ValidateFontSize(parsed);
        }

        var cursorShape = CursorShape.Vintage;
        if (table.TryGetValue("cursor_shape", out var rawShape))
        {
            cursorShape = rawShape switch {
                "Vintage" => CursorShape.Vintage,
                "Bar" => CursorShape.Bar,
                "Underscore" => CursorShape.Underscore,
                "FilledBox" => CursorShape.FilledBox,
                "EmptyBox" => CursorShape.EmptyBox,
                _ => throw new FormatException("terminal.cursor_shape must be Vintage, Bar, Underscore, FilledBox, or EmptyBox.")
            };
        }

        var scrollbarVisibility = ScrollbarVisibility.Visible;
        if (table.TryGetValue("scrollbar_visibility", out var rawScrollbar))
        {
            if (rawScrollbar is not string scrollbarText || !TryParseScrollbarVisibility(scrollbarText, out scrollbarVisibility))
                throw new FormatException("terminal.scrollbar_visibility must be \"Visible\", \"Hidden\", or \"Always\".");
        }

        var intenseTextStyle = table.TryGetValue("intense_text_style", out var rawIntense)
            ? DecodeIntenseTextStyle(rawIntense)
            : IntenseTextStyle.Bright;

        var features = EmptyFeatures;
        if (table.TryGetValue("font_features", out var rawFeatures))
        {
            if (rawFeatures is not TomlTable featureTable)
                throw new FormatException("terminal.font_features must be a table of OpenType tags to integers.");
            if (featureTable.Count > 0)
            {
                var builder = EmptyFeatures.ToBuilder();
                foreach (var (tag, rawValue) in featureTable)
                {
                    if (rawValue is not long intValue || intValue < 0 || intValue > ushort.MaxValue)
                        throw new FormatException($"terminal.font_features.{tag} must be an integer in 0..{ushort.MaxValue}.");
                    uint param = (uint)intValue;
                    ValidateFeature(tag, param);
                    builder[tag] = param;
                }
                features = builder.ToImmutable();
            }
        }

        return new() {
            FontFamilies = families,
            FontSize = fontSize,
            FontFeatures = features,
            CursorShape = cursorShape,
            CursorBlink = ReadBoolean(table, "cursor_blink"),
            ScrollbarVisibility = scrollbarVisibility,
            IntenseTextStyle = intenseTextStyle,
            CopyOnSelection = ReadBoolean(table, "copy_on_selection") ?? false,
            AllowOsc52ClipboardWrite = ReadBoolean(table, "allow_osc52_clipboard_write") ?? false
        };
    }

    static TomlTable Encode(TerminalSettings value)
    {
        if (!Enum.IsDefined(value.CursorShape))
            throw new FormatException("terminal.cursor_shape must be Vintage, Bar, Underscore, FilledBox, or EmptyBox.");
        if (!Enum.IsDefined(value.ScrollbarVisibility))
            throw new FormatException("terminal.scrollbar_visibility must be \"Visible\", \"Hidden\", or \"Always\".");
        var encodedIntense = EncodeIntenseTextStyle(value.IntenseTextStyle);

        var table = new TomlTable();

        if (value.FontFamilies is { Length: > 0 } families)
        {
            var validated = ValidateFontFamilies(families)!.Value;
            var array = new TomlArray();
            foreach (var name in validated) array.Add(name);
            table["font_families"] = array;
        }

        if (value.FontSize is decimal size)
        {
            ValidateFontSize(size);
            // Tomlyn preserves decimal scale. Write whole sizes as integers (14) and fractions without trailing zeros (12.3).
            table["font_size"] = decimal.Truncate(size) == size ? (object)(long)size : (double)size;
        }

        table["cursor_shape"] = value.CursorShape.ToString();

        if (value.CursorBlink is bool blink)
            table["cursor_blink"] = blink;

        table["scrollbar_visibility"] = value.ScrollbarVisibility.ToString();
        table["intense_text_style"] = encodedIntense;
        table["copy_on_selection"] = value.CopyOnSelection;
        table["allow_osc52_clipboard_write"] = value.AllowOsc52ClipboardWrite;

        if (value.FontFeatures.Count > 0)
        {
            var featuresTable = new TomlTable();
            foreach (var (tag, param) in value.FontFeatures.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                ValidateFeature(tag, param);
                featuresTable[tag] = (long)param;
            }
            table["font_features"] = featuresTable;
        }

        return table;
    }
}
