using System.Collections.Immutable;
using System.Text;

namespace Porchlight.Core.Configuration;

/// Windows Terminal's FontFace grammar (til::iterate_font_families), for decoding CLI/WT
/// external inputs and formatting at the native WinRT control boundary.
public static class FontFamilyList
{
    public static IEnumerable<string> Parse(string face)
    {
        var name = new StringBuilder();
        char quote = '\0';
        bool escaped = false, space = false;
        foreach (var ch in face)
        {
            if (!escaped)
            {
                if (ch == '\\') { escaped = true; continue; }
                if ((ch is '\'' or '"') && (quote == '\0' || quote == ch))
                {
                    quote = quote == ch ? '\0' : ch;
                    continue;
                }
                if (quote == '\0' && ch == ' ') { space = name.Length != 0; continue; }
                if (quote == '\0' && ch == ',')
                {
                    if (name.Length != 0) { yield return name.ToString(); name.Clear(); }
                    space = false;
                    continue;
                }
            }
            if (space) { name.Append(' '); space = false; }
            name.Append(ch);
            escaped = false;
        }
        if (quote == '\0' && name.Length != 0) yield return name.ToString();
    }

    public static string Format(IEnumerable<string> names) => string.Join(", ", names.Select(name =>
        name.IndexOfAny([',', '"', '\'', '\\']) >= 0 || name != name.Trim(' ') || name.Contains("  ", StringComparison.Ordinal)
            ? "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : name));

    internal static bool SequenceEqual(ImmutableArray<string> left, ImmutableArray<string> right)
    {
        var leftSpan = left.IsDefault ? [] : left.AsSpan();
        var rightSpan = right.IsDefault ? [] : right.AsSpan();
        return leftSpan.SequenceEqual(rightSpan, StringComparer.Ordinal);
    }

    internal static bool SequenceEqual(ImmutableArray<string>? left, ImmutableArray<string>? right) =>
        (left, right) switch {
            (null, null) => true,
            ({ } l, { } r) => SequenceEqual(l, r),
            _ => false
        };

    internal static int SequenceHashCode(ImmutableArray<string> families)
    {
        if (families.IsDefaultOrEmpty) return 0;
        var hash = new HashCode();
        hash.Add(families.Length);
        foreach (var family in families) hash.Add(family, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
