using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Porchlight.Core;

namespace Porchlight.App;

internal sealed record PickerLabel(string Leading, string Search, BackstageDetail Detail = default);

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
        var (leading, search, detail) = label;
        string value = string.IsNullOrWhiteSpace(detail.Value) ? "" : detail.Value;
        string cue = value.Length == 0 ? "" : detail.Cue;
        string separator = leading.Length > 0 && value.Length > 0 ? " · " : "";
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

            if (!Fits(leading + separator + cue + value))
            {
                int match = search.Length == 0 ? -1 : leading.IndexOf(search, StringComparison.OrdinalIgnoreCase);
                if (match > 0 && !Fits(leading[..(match + search.Length)] + "…"))
                    leading = "…" + leading[match..];
                string full = value;
                if (folder) value = ShortenFolder(leading + separator, full, Fits);
                int at = search.Length == 0 || match >= 0 ? -1 : full.IndexOf(search, StringComparison.OrdinalIgnoreCase);
                if (at >= 0 && (folder ? !value.Contains(search, StringComparison.OrdinalIgnoreCase) :
                    !Fits(leading + separator + cue + full[..(at + search.Length)] + "…")))
                {
                    // Give the actual match priority, then its relationship cue, then the locator.
                    string omitted = at == 0 ? "" : "…";
                    string required = omitted + full.Substring(at, search.Length);
                    if (at + search.Length < full.Length) required += "…";
                    if (!Fits(leading + separator + cue + required))
                    {
                        leading = separator = "";
                        if (!Fits(cue + required)) cue = "";
                    }
                    value = Fits(leading + separator + cue + full) ? full : omitted + full[at..];
                }
            }
        }
        block.TextHighlighters.Clear();
        block.Text = leading + separator + cue + value;
        if (search.Length == 0) return;
        var highlight = new TextHighlighter();
        // Only supplied fields are searchable, never separators or From/Under cues.
        Highlight(leading, 0);
        Highlight(value, leading.Length + separator.Length + cue.Length);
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
