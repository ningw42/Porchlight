using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace Porchlight.App;

internal sealed record PickerLabel(string Text, string Search, string? Detail = null, bool IsFolder = false);

// Format only realized labels. Measure with the actual font and available width, not a
// character limit: a checkmark, execution cue, indent or text scaling changes that width.
internal sealed class BackstageText : DependencyObject
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.RegisterAttached(
        "Label", typeof(PickerLabel), typeof(BackstageText), new PropertyMetadata(null, LabelChanged));

    public static PickerLabel? GetLabel(TextBlock block) => block.GetValue(LabelProperty) as PickerLabel;
    public static void SetLabel(TextBlock block, PickerLabel label) => block.SetValue(LabelProperty, label);

    static void LabelChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var block = (TextBlock)sender;
        if (args.OldValue == null) block.SizeChanged += (_, _) => Render(block);
        Render(block);
    }

    static void Render(TextBlock block)
    {
        if (GetLabel(block) is not { } label) return;
        var search = label.Search;
        var text = block.RenderSize.Width > 0 && (label.IsFolder || search.Length > 0) ? Fit(block, label) : label.Text;
        block.TextHighlighters.Clear();
        block.Text = text;
        if (search.Length == 0) return;
        var highlight = new TextHighlighter();
        int start = 0;
        while ((start = text.IndexOf(search, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            highlight.Ranges.Add(new TextRange { StartIndex = start, Length = search.Length });
            start += search.Length;
        }
        if (highlight.Ranges.Count != 0) block.TextHighlighters.Add(highlight);
    }

    static string Fit(TextBlock block, PickerLabel label)
    {
        var probe = new TextBlock { FontFamily = block.FontFamily, FontSize = block.FontSize, FontWeight = block.FontWeight };
        bool Fits(string value)
        {
            probe.Text = value;
            probe.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width <= block.RenderSize.Width;
        }

        var (text, search, detail, folder) = label;
        if (Fits(text)) return text;
        int detailStart = string.IsNullOrWhiteSpace(detail) ? text.Length : text.Length - detail.Length;
        string compact = folder ? ShortenFolder(text[..detailStart], detail!, Fits) : text;
        int match = search.Length == 0 ? -1 : text.IndexOf(search, StringComparison.OrdinalIgnoreCase);
        if (match < 0 || (folder ? compact.Contains(search, StringComparison.OrdinalIgnoreCase) :
            Fits(text[..(match + search.Length)] + "…")))
            return compact;

        // The matching substring would be elided. Retain the locator and relationship
        // cue when possible and let native trailing ellipsis handle the remainder.
        int keep = match < detailStart ? 0 : detailStart;
        if (match >= detailStart && !folder)
        {
            if (detail!.StartsWith("From ", StringComparison.Ordinal)) keep += 5;
            if (detail.StartsWith("Under ", StringComparison.Ordinal)) keep += 6;
        }
        string prefix = text[..Math.Min(keep, match)] + "…";
        if (!Fits(prefix + search + "…")) prefix = "…";
        return prefix + text[match..];
    }

    static string ShortenFolder(string prefix, string folder, Func<string, bool> fits)
    {
        // Find the longest fitting suffix without splitting a text element. Prefer a
        // whole trailing path, then use remaining room for the leading component.
        var offsets = StringInfo.ParseCombiningCharacters(folder);
        int lo = 0, hi = offsets.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (fits(prefix + "…" + folder[offsets[mid]..])) hi = mid;
            else lo = mid + 1;
        }
        if (lo == offsets.Length) return prefix + "…";
        int cut = offsets[lo];
        int boundary = folder.IndexOfAny(['/', '\\'], cut);
        if (boundary < 0 || boundary == folder.Length - 1) return prefix + "…" + folder[cut..];
        var suffix = folder[boundary..];
        int first = folder.IndexOfAny(['/', '\\'], 1);
        if (first > 0 && first < boundary && fits(prefix + folder[..first] + "…" + suffix))
            return prefix + folder[..first] + "…" + suffix;
        return prefix + "…" + suffix;
    }
}
