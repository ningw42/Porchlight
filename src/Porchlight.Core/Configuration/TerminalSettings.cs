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

    public static SettingsSection<TerminalSettings> Section { get; } = new("terminal", Decode, Encode);

    public bool Equals(TerminalSettings? other) =>
        other is not null &&
        FamiliesEqual(fontFamilies, other.fontFamilies) &&
        FontSize == other.FontSize &&
        FeaturesEqual(fontFeatures, other.fontFeatures) &&
        CursorShape == other.CursorShape &&
        CursorBlink == other.CursorBlink;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        if (fontFamilies is { } families)
        {
            hash.Add(families.Length);
            foreach (var family in families) hash.Add(family, StringComparer.Ordinal);
        }
        hash.Add(FontSize);
        int featureHash = fontFeatures.Count;
        foreach (var (tag, value) in fontFeatures)
            featureHash ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(tag), value);
        hash.Add(featureHash);
        hash.Add(CursorShape);
        hash.Add(CursorBlink);
        return hash.ToHashCode();
    }

    static bool FamiliesEqual(ImmutableArray<string>? left, ImmutableArray<string>? right)
    {
        if (left is null && right is null) return true;
        if (left is null || right is null) return false;
        return left.Value.AsSpan().SequenceEqual(right.Value.AsSpan(), StringComparer.Ordinal);
    }

    static bool FeaturesEqual(ImmutableDictionary<string, uint> left, ImmutableDictionary<string, uint> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
            if (!right.TryGetValue(key, out var other) || value != other) return false;
        return true;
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
                var builder = ImmutableArray.CreateBuilder<string>(array.Count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in array)
                {
                    if (item is not string name || string.IsNullOrWhiteSpace(name))
                        throw new FormatException("terminal.font_families entries must be non-empty strings.");
                    if (!seen.Add(name))
                        throw new FormatException($"terminal.font_families contains duplicate family '{name}'.");
                    builder.Add(name);
                }
                families = builder.MoveToImmutable();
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
            if (parsed <= 0m || parsed > MaxFontSize)
                throw new FormatException("terminal.font_size must be a finite number in (0, 128].");
            fontSize = parsed;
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

        bool? cursorBlink = null;
        if (table.TryGetValue("cursor_blink", out var rawBlink))
        {
            if (rawBlink is not bool b)
                throw new FormatException("terminal.cursor_blink must be a boolean.");
            cursorBlink = b;
        }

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
                    if (!TerminalFont.IsValidOpenTypeTag(tag))
                        throw new FormatException($"terminal.font_features.{tag} must be a four-character printable ASCII tag.");
                    if (rawValue is not long intValue || intValue < 0 || intValue > ushort.MaxValue)
                        throw new FormatException($"terminal.font_features.{tag} must be an integer in 0..{ushort.MaxValue}.");
                    builder[tag] = (uint)intValue;
                }
                features = builder.ToImmutable();
            }
        }

        return new() {
            FontFamilies = families,
            FontSize = fontSize,
            FontFeatures = features,
            CursorShape = cursorShape,
            CursorBlink = cursorBlink
        };
    }

    static TomlTable Encode(TerminalSettings value)
    {
        if (!Enum.IsDefined(value.CursorShape))
            throw new FormatException("terminal.cursor_shape must be Vintage, Bar, Underscore, FilledBox, or EmptyBox.");

        var table = new TomlTable();

        if (value.FontFamilies is { Length: > 0 } families)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var array = new TomlArray();
            foreach (var name in families)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new FormatException("terminal.font_families entries must be non-empty strings.");
                if (!seen.Add(name))
                    throw new FormatException($"terminal.font_families contains duplicate family '{name}'.");
                array.Add(name);
            }
            table["font_families"] = array;
        }

        if (value.FontSize is decimal size)
        {
            if (size <= 0m || size > MaxFontSize)
                throw new FormatException("terminal.font_size must be a finite number in (0, 128].");
            // Tomlyn does not serialize C# decimal as a TOML scalar; emit whole numbers as long and fractions as double.
            table["font_size"] = decimal.Truncate(size) == size ? (object)(long)size : (double)size;
        }

        table["cursor_shape"] = value.CursorShape.ToString();

        if (value.CursorBlink is bool blink)
            table["cursor_blink"] = blink;

        if (value.FontFeatures.Count > 0)
        {
            var featuresTable = new TomlTable();
            foreach (var (tag, param) in value.FontFeatures.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!TerminalFont.IsValidOpenTypeTag(tag))
                    throw new FormatException($"terminal.font_features.{tag} must be a four-character printable ASCII tag.");
                if (param > ushort.MaxValue)
                    throw new FormatException($"terminal.font_features.{tag} must be an integer in 0..{ushort.MaxValue}.");
                featuresTable[tag] = (long)param;
            }
            table["font_features"] = featuresTable;
        }

        return table;
    }
}
