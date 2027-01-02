using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

// All ranges are half-open UTF-16 offsets in the same transitory document.
internal readonly record struct CompositionSelection(int Start, int End, ActiveEnd ActiveEnd = ActiveEnd.End, bool Interim = false)
{
    internal CompositionSelection AfterPrefix(int length) =>
        new(Math.Max(0, Start - length), Math.Max(0, End - length), ActiveEnd, Interim);
}

internal sealed record TransitoryDocument(string Text, (int Start, int End)[] Ranges,
    CompositionSelection Selection = default, PreeditClause[]? Clauses = null);

internal sealed record PreeditSnapshot(string Text, CompositionSelection Selection, PreeditClause[] Clauses)
{
    internal unsafe Preedit ToNative(char* text, PreeditClause* clauses) => new()
    {
        Text = text, Length = (uint)Text.Length, Clauses = clauses, ClauseCount = (uint)Clauses.Length,
        SelectionStart = (uint)Selection.Start, SelectionEnd = (uint)Selection.End,
        ActiveEnd = Selection.ActiveEnd, Interim = (byte)(Selection.Interim ? 1 : 0)
    };
}

internal readonly record struct NormalizedEdit(string? Committed, PreeditSnapshot? Next);

internal static class CompositionNormalizer
{
    internal static NormalizedEdit? Normalize(TransitoryDocument document, bool active)
    {
        var text = document.Text;
        // Native validates the two strings separately. Check offsets that could be
        // lost when we slice or discard metadata for the finalized prefix.
        bool Boundary(int offset) => offset >= 0 && offset <= text.Length &&
            (offset == text.Length || !char.IsLowSurrogate(text[offset]));
        bool Range(int start, int end) => start <= end && Boundary(start) && Boundary(end);
        var selection = document.Selection;
        if (!Range(selection.Start, selection.End) ||
            document.Ranges.Any(r => !Range(r.Start, r.End)) ||
            document.Clauses?.Any(c => !Range((int)c.Start, (int)c.End)) == true) return null;

        if (!active && document.Ranges.Length == 0 && !selection.Interim)
            return new(text.Length == 0 ? null : text, null);
        // An open composition without resolved ranges owns the entire text.
        int prefix = selection.Interim ? selection.Start : document.Ranges.Length == 0 ? 0 : text.Length;
        foreach (var range in document.Ranges) prefix = Math.Min(prefix, range.Start);
        var clauses = new List<PreeditClause>();
        foreach (var clause in document.Clauses ?? [])
        {
            if (clause.End <= prefix) continue;
            clauses.Add(new()
            {
                Start = Math.Max(clause.Start, (uint)prefix) - (uint)prefix,
                End = clause.End - (uint)prefix, Style = clause.Style
            });
        }
        return new(prefix == 0 ? null : text[..prefix], new(text[prefix..], selection.AfterPrefix(prefix), [.. clauses]));
    }
}
