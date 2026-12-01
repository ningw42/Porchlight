using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace Porchlight.Core.Configuration;

/// Ordered font configuration in Core domain types. Formatting into Windows Terminal's
/// comma-quoted FontFace syntax happens only at the native control seam.
public sealed record TerminalFont
{
    public static ImmutableArray<string> DefaultFamilies { get; } =
        ["Cascadia Code", "KaiTi", "SimHei", "Segoe UI Emoji", "Symbols Nerd Font Mono"];

    readonly ImmutableArray<string> families = DefaultFamilies;

    public ImmutableArray<string> Families
    {
        get => families;
        init => families = value.IsDefault ? ImmutableArray<string>.Empty : value;
    }

    public decimal Size { get; init; } = 14m;
    public ushort Weight { get; init; } = 400;
    public string CellHeight { get; init; } = "";
    public string CellWidth { get; init; } = "";
    public bool BuiltinGlyphs { get; init; } = true;
    public bool ColorGlyphs { get; init; } = true;
    public Dictionary<string, uint> Features { get; init; } = new(StringComparer.Ordinal) { ["ss01"] = 0, ["calt"] = 1 };
    public Dictionary<string, float> Axes { get; init; } = new(StringComparer.Ordinal);

    public static bool IsValidOpenTypeTag(string tag) =>
        tag.Length == 4 && tag.All(ch => ch is >= ' ' and <= '~');

    public bool Equals(TerminalFont? other) =>
        other is not null &&
        FontFamilyList.SequenceEqual(families, other.families) &&
        Size == other.Size &&
        Weight == other.Weight &&
        CellHeight == other.CellHeight &&
        CellWidth == other.CellWidth &&
        BuiltinGlyphs == other.BuiltinGlyphs &&
        ColorGlyphs == other.ColorGlyphs &&
        MapsEqual(Features, other.Features) &&
        MapsEqual(Axes, other.Axes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FontFamilyList.SequenceHashCode(families));
        hash.Add(Size);
        hash.Add(Weight);
        hash.Add(CellHeight, StringComparer.Ordinal);
        hash.Add(CellWidth, StringComparer.Ordinal);
        hash.Add(BuiltinGlyphs);
        hash.Add(ColorGlyphs);
        hash.Add(MapHashCode(Features));
        hash.Add(MapHashCode(Axes));
        return hash.ToHashCode();
    }

    internal static bool MapsEqual<TValue>(IReadOnlyDictionary<string, TValue> left, IReadOnlyDictionary<string, TValue> right)
        where TValue : IEquatable<TValue>
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
            if (!right.TryGetValue(key, out var other) || !value.Equals(other)) return false;
        return true;
    }

    internal static int MapHashCode<TValue>(IReadOnlyDictionary<string, TValue> map)
    {
        int acc = map.Count;
        foreach (var (key, value) in map)
            acc ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(key), value);
        return acc;
    }

    public static TerminalFont ReadWindowsTerminalDefaults(Stream input)
    {
        try
        {
            using var doc = JsonDocument.Parse(input, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var font = doc.RootElement.GetProperty("profiles").GetProperty("defaults").GetProperty("font");
            decimal size = 12m;
            if (font.TryGetProperty("size", out var s))
            {
                if (s.ValueKind != JsonValueKind.Number ||
                    !decimal.TryParse(s.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out size) ||
                    size <= 0m)
                    throw new FormatException("Invalid Windows Terminal font.size.");
            }
            ImmutableArray<string> parsedFamilies;
            if (font.TryGetProperty("face", out var face))
            {
                var rawFace = face.GetString() ?? throw new FormatException("Invalid font.face.");
                parsedFamilies = [.. FontFamilyList.Parse(rawFace)];
                if (parsedFamilies.Length == 0)
                    throw new FormatException("Invalid font.face.");
            }
            else
            {
                parsedFamilies = ["Cascadia Mono"];
            }
            return new() {
                Families = parsedFamilies,
                Size = size, Weight = font.TryGetProperty("weight", out var weight) ? WeightValue(weight) : (ushort)400,
                CellHeight = Dimension("cellHeight"), CellWidth = Dimension("cellWidth"),
                BuiltinGlyphs = !font.TryGetProperty("builtinGlyphs", out var b) || b.GetBoolean(),
                ColorGlyphs = !font.TryGetProperty("colorGlyphs", out var c) || c.GetBoolean(),
                Features = FeatureTags(), Axes = AxisTags()
            };

            string Dimension(string key) => !font.TryGetProperty(key, out var value) ? "" : value.ValueKind switch {
                JsonValueKind.String => value.GetString()!, JsonValueKind.Number => value.GetRawText(),
                _ => throw new FormatException($"Invalid Windows Terminal font.{key}.")
            };
            Dictionary<string, uint> FeatureTags()
            {
                var tags = new Dictionary<string, uint>(StringComparer.Ordinal);
                if (font.TryGetProperty("features", out var map)) foreach (var entry in map.EnumerateObject())
                {
                    if (!IsValidOpenTypeTag(entry.Name) || entry.Value.ValueKind != JsonValueKind.Number ||
                        !entry.Value.TryGetUInt16(out ushort value))
                        throw new FormatException("Windows Terminal font.features needs four-character tags and integer values in 0..65535.");
                    tags[entry.Name] = value;
                }
                return tags;
            }
            Dictionary<string, float> AxisTags()
            {
                var tags = new Dictionary<string, float>(StringComparer.Ordinal);
                if (font.TryGetProperty("axes", out var map)) foreach (var entry in map.EnumerateObject())
                {
                    if (!IsValidOpenTypeTag(entry.Name) ||
                        !entry.Value.TryGetSingle(out float value) || !float.IsFinite(value))
                        throw new FormatException("Windows Terminal font.axes needs four-character tags and numeric values.");
                    tags[entry.Name] = value;
                }
                return tags;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or OverflowException)
        { throw new FormatException("Cannot read profiles.defaults.font from this Windows Terminal settings.json."); }
    }

    static ushort WeightValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt16(out var n) && n is >= 1 and <= 1000) return n;
        return (value.ValueKind == JsonValueKind.String ? value.GetString() : null) switch {
            "thin" => 100, "extra-light" => 200, "light" => 300, "semi-light" => 350, "normal" => 400,
            "medium" => 500, "semi-bold" => 600, "bold" => 700, "extra-bold" => 800, "black" => 900,
            "extra-black" => 950, _ => throw new FormatException("Invalid Windows Terminal font.weight.")
        };
    }
}
