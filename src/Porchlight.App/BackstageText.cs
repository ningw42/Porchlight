using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Porchlight.Core;

namespace Porchlight.App;

internal sealed record PickerLabel(string Text, string Search, BackstageDetail Detail = default);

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
        var (text, search, detail) = label;
        string value = string.IsNullOrWhiteSpace(detail.Value) ? "" : detail.Value;
        int cue = value.Length > 0 ? detail.Cue.Length : 0;
        int start = text.Length - value.Length;
        string leading = text[..(start - cue)];
        string prefix = text[(start - cue)..start];
        // A recycled auto-sized header may still have the previous title's width.
        double width = double.IsFinite(block.MaxWidth) ? block.MaxWidth : block.RenderSize.Width;
        bool folder = value.Length > 0 && detail.Kind == BackstageDetailKind.Folder;
        if (width > 0 && (folder || search.Length > 0))
        {
            var probe = new TextBlock { FontFamily = block.FontFamily, FontSize = block.FontSize, FontWeight = block.FontWeight };
            bool Fits(string s)
            {
                probe.Text = s;
                probe.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                return probe.DesiredSize.Width <= width;
            }

            if (!Fits(text))
            {
                int match = search.Length == 0 ? -1 : leading.IndexOf(search, StringComparison.OrdinalIgnoreCase);
                if (match >= 0 && !Fits(leading[..(match + search.Length)] + "…"))
                    leading = "…" + leading[match..];
                var full = value;
                if (folder) value = ShortenFolder(leading, full, Fits);
                // Keep the locator and cue beside an otherwise elided match if possible.
                int at = search.Length == 0 || match >= 0 ? -1 : full.IndexOf(search, StringComparison.OrdinalIgnoreCase);
                if (at >= 0 && (folder ? !value.Contains(search, StringComparison.OrdinalIgnoreCase) :
                    !Fits(leading + prefix + full[..(at + search.Length)] + "…")))
                {
                    if (!Fits(leading + prefix + "…" + search + "…")) leading = prefix = "";
                    value = "…" + full[at..];
                }
            }
        }
        block.TextHighlighters.Clear();
        block.Text = leading + prefix + value;
        if (search.Length == 0) return;
        var highlight = new TextHighlighter();
        // The synthetic From/Under cue isn't searchable metadata.
        Highlight(leading, 0);
        Highlight(value, leading.Length + prefix.Length);
        if (highlight.Ranges.Count != 0) block.TextHighlighters.Add(highlight);

        void Highlight(string part, int offset)
        {
            int index = 0;
            while ((index = part.IndexOf(search, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                highlight.Ranges.Add(new TextRange { StartIndex = offset + index, Length = search.Length });
                index += search.Length;
            }
        }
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
        if (lo == offsets.Length) return "…";
        int cut = offsets[lo];
        int boundary = folder.IndexOfAny(['/', '\\'], cut);
        // Don't reduce a long path to a common leaf (e.g. /artifacts) if part of
        // its parent also fits and is the only distinction between two sessions.
        if (boundary < 0 || folder.AsSpan(boundary + 1).IndexOfAny('/', '\\') < 0) return "…" + folder[cut..];
        var suffix = folder[boundary..];
        int first = folder.IndexOfAny(['/', '\\'], 1);
        if (first > 0 && first < boundary && fits(prefix + folder[..first] + "…" + suffix))
            return folder[..first] + "…" + suffix;
        return "…" + suffix;
    }
}
