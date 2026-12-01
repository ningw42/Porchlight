using Tomlyn.Model;
using Tomlyn.Syntax;

namespace Porchlight.Core.Configuration;

/// Patches leaf diffs between Encode(before) and Encode(after) directly into Tomlyn's lossless
/// DocumentSyntax CST so untouched tables, blocked sections, comments inside arrays, comments-only
/// files, literal quoting, and unterminated EOF comments survive edits intact.
internal static class TomlDocumentPatcher
{
    static readonly TomlTable EmptyTable = new();

    readonly record struct KeyValueLocation(SyntaxList<KeyValueSyntax> OwnerList, int Index, KeyValueSyntax KeyValue, TableSyntax? OwnerTable);
    readonly record struct InlineLocation(InlineTableSyntax OwnerInline, int Index, InlineTableItemSyntax Item, KeyValueLocation RootKeyValue);

    public static void PatchSection(DocumentSyntax document, string sectionName, TomlTable beforeEncoded, TomlTable afterEncoded)
    {
        if (TomlValuesEqual(beforeEncoded, afterEncoded)) return;
        PatchTableDiff(document, [sectionName], beforeEncoded, afterEncoded);
    }

    static void PatchTableDiff(DocumentSyntax document, string[] prefix, TomlTable before, TomlTable after)
    {
        foreach (var (key, beforeVal) in before)
        {
            if (after.ContainsKey(key)) continue;
            var path = Append(prefix, key);
            if (beforeVal is TomlTable beforeSub)
                PatchTableDiff(document, path, beforeSub, EmptyTable);
            else
                RemoveLeaf(document, path);
        }

        foreach (var (key, afterVal) in after)
        {
            var path = Append(prefix, key);
            if (before.TryGetValue(key, out var beforeVal))
            {
                if (TomlValuesEqual(beforeVal, afterVal)) continue;

                if (beforeVal is TomlTable beforeSub && afterVal is TomlTable afterSub)
                {
                    PatchTableDiff(document, path, beforeSub, afterSub);
                }
                else if (beforeVal is TomlTable oldSub)
                {
                    PatchTableDiff(document, path, oldSub, EmptyTable);
                    SetLeaf(document, path, afterVal);
                }
                else if (afterVal is TomlTable newSub)
                {
                    RemoveLeaf(document, path);
                    PatchTableDiff(document, path, EmptyTable, newSub);
                }
                else
                {
                    SetLeaf(document, path, afterVal);
                }
            }
            else
            {
                if (afterVal is TomlTable afterSub)
                    PatchTableDiff(document, path, EmptyTable, afterSub);
                else
                    SetLeaf(document, path, afterVal);
            }
        }
    }

    static void SetLeaf(DocumentSyntax document, string[] path, object value)
    {
        if (TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
        {
            var target = inlineLoc?.Item.KeyValue ?? kvLoc!.Value.KeyValue;
            var oldValue = target.Value;
            var newValue = CreateValueSyntax(value);
            if (oldValue != null)
            {
                CopyEdgeTrivia(oldValue, newValue);
            }
            target.Value = newValue;
            return;
        }

        var tablePath = path[..^1];
        var leafKey = path[^1];

        // 1. Existing standard [table] matching tablePath exactly.
        if (FindExactTable(document, tablePath) is { } existingTable)
        {
            EnsureTrailingNewLine(existingTable);
            existingTable.Items.Add(CreateKeyValue([leafKey], value));
            return;
        }

        // 2. Existing inline table at tablePath (TOML forbids reopening an inline table as [table]).
        if (TryFindInlineTable(document, tablePath) is { } existingInline)
        {
            AppendInlineItem(existingInline, leafKey, value);
            return;
        }

        // 3. Existing top-level dotted key under tablePath[0] (TOML forbids reopening via [table]).
        if (HasDottedPrefix(document.KeyValues, [tablePath[0]]))
        {
            EnsureTrailingNewLine(document.KeyValues);
            document.KeyValues.Add(CreateKeyValue(path, value));
            return;
        }

        // 4. Existing parent [table] that already defines subtable via dotted keys.
        for (int len = tablePath.Length - 1; len >= 1; len--)
        {
            if (FindExactTable(document, tablePath[..len]) is { } parentTable &&
                HasDottedPrefix(parentTable.Items, tablePath[len..]))
            {
                EnsureTrailingNewLine(parentTable);
                parentTable.Items.Add(CreateKeyValue(path[len..], value));
                return;
            }
        }

        // 5. Append a new standard [table] at the end of the document, preserving EOF / comments-only trivia.
        PrepareDocumentForNewTable(document);
        var table = CreateTable(tablePath);
        table.Items.Add(CreateKeyValue([leafKey], value));
        document.Tables.Add(table);
    }

    static void RemoveLeaf(DocumentSyntax document, string[] path)
    {
        if (!TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
            return;

        if (inlineLoc is { } inline)
        {
            var items = inline.OwnerInline.Items;
            items.RemoveChildAt(inline.Index);
            if (items.ChildrenCount > 0)
            {
                var last = items.GetChild(items.ChildrenCount - 1);
                if (last != null) last.Comma = null;
            }
            else
            {
                RemoveKeyValue(document, inline.RootKeyValue);
            }
            return;
        }

        RemoveKeyValue(document, kvLoc!.Value);
    }

    static void RemoveKeyValue(DocumentSyntax document, KeyValueLocation loc)
    {
        var trailingComments = ExtractCommentTrivia(loc.KeyValue.EndOfLineToken?.TrailingTrivia);
        if (trailingComments.Count > 0)
        {
            if (loc.Index > 0 && loc.OwnerList.GetChild(loc.Index - 1) is { } prevKv)
                AppendTriviaToNodeEnd(prevKv, trailingComments);
            else if (loc.OwnerTable?.EndOfLineToken is { } headerEol)
                AppendTrivia(headerEol, trailingComments);
            else
                AppendLeadingTrivia(document, trailingComments);
        }

        loc.OwnerList.RemoveChildAt(loc.Index);

        if (loc.OwnerTable is { } table && table.Items.ChildrenCount == 0)
            RemoveEmptyTable(document, table);
    }

    static void RemoveEmptyTable(DocumentSyntax document, TableSyntax table)
    {
        int tableIndex = -1;
        for (int i = 0; i < document.Tables.ChildrenCount; i++)
        {
            if (ReferenceEquals(document.Tables.GetChild(i), table)) { tableIndex = i; break; }
        }
        if (tableIndex < 0) return;

        var preserved = new List<SyntaxTrivia>();
        preserved.AddRange(ExtractCommentTrivia(table.LeadingTrivia));
        preserved.AddRange(ExtractCommentTrivia(FirstToken(table)?.LeadingTrivia));
        preserved.AddRange(ExtractCommentTrivia(table.EndOfLineToken?.TrailingTrivia));

        if (preserved.Count > 0)
        {
            if (tableIndex > 0 && document.Tables.GetChild(tableIndex - 1) is { } prevTable)
                AppendTriviaToNodeEnd(prevTable, preserved);
            else if (document.KeyValues.ChildrenCount > 0 && document.KeyValues.GetChild(document.KeyValues.ChildrenCount - 1) is { } prevKv)
                AppendTriviaToNodeEnd(prevKv, preserved);
            else
                AppendLeadingTrivia(document, preserved);
        }

        document.Tables.RemoveChildAt(tableIndex);
    }

    static bool TryFindLeaf(DocumentSyntax document, ReadOnlySpan<string> path,
        out KeyValueLocation? kvLocation, out InlineLocation? inlineLocation)
    {
        kvLocation = null;
        inlineLocation = null;

        if (SearchKeyValues(document.KeyValues, null, path, out kvLocation, out inlineLocation))
            return true;

        for (int i = 0; i < document.Tables.ChildrenCount; i++)
        {
            if (document.Tables.GetChild(i) is not TableSyntax table || table.Name == null) continue;
            var tableParts = GetKeyParts(table.Name);
            if (!IsStrictPrefix(tableParts, path)) continue;
            if (SearchKeyValues(table.Items, table, path[tableParts.Length..], out kvLocation, out inlineLocation))
                return true;
        }

        return false;
    }

    static bool SearchKeyValues(SyntaxList<KeyValueSyntax> list, TableSyntax? ownerTable, ReadOnlySpan<string> path,
        out KeyValueLocation? kvLocation, out InlineLocation? inlineLocation)
    {
        kvLocation = null;
        inlineLocation = null;

        for (int i = 0; i < list.ChildrenCount; i++)
        {
            if (list.GetChild(i) is not { Key: not null } kv) continue;
            var kvParts = GetKeyParts(kv.Key);
            if (PartsEqual(kvParts, path))
            {
                kvLocation = new KeyValueLocation(list, i, kv, ownerTable);
                return true;
            }
            if (kv.Value is InlineTableSyntax inline && IsStrictPrefix(kvParts, path))
            {
                var rootLoc = new KeyValueLocation(list, i, kv, ownerTable);
                if (SearchInlineTable(inline, path[kvParts.Length..], rootLoc, out inlineLocation))
                    return true;
            }
        }
        return false;
    }

    static bool SearchInlineTable(InlineTableSyntax inline, ReadOnlySpan<string> path, KeyValueLocation rootLoc,
        out InlineLocation? inlineLocation)
    {
        inlineLocation = null;
        for (int i = 0; i < inline.Items.ChildrenCount; i++)
        {
            if (inline.Items.GetChild(i) is not { KeyValue.Key: not null } item) continue;
            var parts = GetKeyParts(item.KeyValue.Key);
            if (PartsEqual(parts, path))
            {
                inlineLocation = new InlineLocation(inline, i, item, rootLoc);
                return true;
            }
            if (item.KeyValue.Value is InlineTableSyntax nested && IsStrictPrefix(parts, path) &&
                SearchInlineTable(nested, path[parts.Length..], rootLoc, out inlineLocation))
            {
                return true;
            }
        }
        return false;
    }

    static InlineTableSyntax? TryFindInlineTable(DocumentSyntax document, ReadOnlySpan<string> tablePath) =>
        TryFindLeaf(document, tablePath, out var kvLoc, out var inlineLoc)
            ? (inlineLoc?.Item.KeyValue?.Value ?? kvLoc?.KeyValue.Value) as InlineTableSyntax
            : null;

    static TableSyntax? FindExactTable(DocumentSyntax document, ReadOnlySpan<string> tablePath)
    {
        for (int i = 0; i < document.Tables.ChildrenCount; i++)
        {
            if (document.Tables.GetChild(i) is TableSyntax table && table.Name != null &&
                PartsEqual(GetKeyParts(table.Name), tablePath))
                return table;
        }
        return null;
    }

    static bool HasDottedPrefix(SyntaxList<KeyValueSyntax> list, ReadOnlySpan<string> prefix)
    {
        for (int i = 0; i < list.ChildrenCount; i++)
        {
            if (list.GetChild(i) is not { Key: not null } kv) continue;
            var parts = GetKeyParts(kv.Key);
            if (parts.Length > prefix.Length && IsStrictPrefix(prefix, parts))
                return true;
        }
        return false;
    }

    static void PrepareDocumentForNewTable(DocumentSyntax document)
    {
        if (document.KeyValues.ChildrenCount == 0 && document.Tables.ChildrenCount == 0)
        {
            if (document.TrailingTrivia is { Count: > 0 } trailing)
            {
                var leading = document.LeadingTrivia ??= [];
                leading.AddRange(trailing);
                document.TrailingTrivia = null;
            }
            if (document.LeadingTrivia is { Count: > 0 } docLeading && !TriviaEndsWithNewLine(docLeading))
                docLeading.Add(SyntaxFactory.NewLineTrivia());
            return;
        }

        SyntaxNode lastNode = document.Tables.ChildrenCount > 0
            ? document.Tables.GetChild(document.Tables.ChildrenCount - 1)!
            : document.KeyValues.GetChild(document.KeyValues.ChildrenCount - 1)!;

        if (document.TrailingTrivia is { Count: > 0 } docTrailing)
        {
            AppendTriviaToNodeEnd(lastNode, docTrailing);
            document.TrailingTrivia = null;
        }

        EnsureTrailingNewLine(lastNode);
    }

    static void EnsureTrailingNewLine(SyntaxNode node)
    {
        var lastToken = LastToken(node);
        if (lastToken == null) return;
        if (!TokenEndsWithNewLine(lastToken))
        {
            var trailing = lastToken.TrailingTrivia ??= [];
            trailing.Add(SyntaxFactory.NewLineTrivia());
        }
    }

    static bool TokenEndsWithNewLine(SyntaxToken token)
    {
        if (token.TrailingTrivia is { Count: > 0 } trivia)
            return TriviaEndsWithNewLine(trivia);
        return token.Text is { Length: > 0 } text && (text[^1] == '\n' || text[^1] == '\r');
    }

    static bool TriviaEndsWithNewLine(List<SyntaxTrivia> trivia)
    {
        for (int i = trivia.Count - 1; i >= 0; i--)
        {
            var text = trivia[i].Text;
            if (string.IsNullOrEmpty(text)) continue;
            return text[^1] == '\n' || text[^1] == '\r';
        }
        return false;
    }

    static List<SyntaxTrivia> ExtractCommentTrivia(List<SyntaxTrivia>? trivia)
    {
        if (trivia is not { Count: > 0 } || !trivia.Any(t => t.Kind == TokenKind.Comment))
            return [];
        return [.. trivia];
    }

    static void AppendTriviaToNodeEnd(SyntaxNode node, List<SyntaxTrivia> trivia)
    {
        var last = LastToken(node);
        if (last == null) return;
        AppendTrivia(last, trivia);
    }

    static void AppendTrivia(SyntaxToken token, List<SyntaxTrivia> trivia)
    {
        var list = token.TrailingTrivia ??= [];
        list.AddRange(trivia);
    }

    static void AppendLeadingTrivia(DocumentSyntax document, List<SyntaxTrivia> trivia)
    {
        var leading = document.LeadingTrivia ??= [];
        leading.AddRange(trivia);
        if (!TriviaEndsWithNewLine(leading))
            leading.Add(SyntaxFactory.NewLineTrivia());
    }

    static void CopyEdgeTrivia(SyntaxNode source, SyntaxNode target)
    {
        if (FirstToken(source) is { LeadingTrivia: { Count: > 0 } leading } && FirstToken(target) is { } targetFirst)
            targetFirst.LeadingTrivia = [.. leading];
        if (LastToken(source) is { TrailingTrivia: { Count: > 0 } trailing } && LastToken(target) is { } targetLast)
            targetLast.TrailingTrivia = [.. trailing];
    }

    static SyntaxToken? FirstToken(SyntaxNode node)
    {
        if (node is SyntaxToken token) return token;
        for (int i = 0; i < node.ChildrenCount; i++)
        {
            if (node.GetChild(i) is { } child && FirstToken(child) is { } found)
                return found;
        }
        return null;
    }

    static SyntaxToken? LastToken(SyntaxNode node)
    {
        if (node is SyntaxToken token) return token;
        for (int i = node.ChildrenCount - 1; i >= 0; i--)
        {
            if (node.GetChild(i) is { } child && LastToken(child) is { } found)
                return found;
        }
        return null;
    }

    static void AppendInlineItem(InlineTableSyntax inline, string key, object value)
    {
        if (inline.Items.ChildrenCount > 0 && inline.Items.GetChild(inline.Items.ChildrenCount - 1) is { } prev)
        {
            var comma = SyntaxFactory.Token(TokenKind.Comma);
            comma.TrailingTrivia = [SyntaxFactory.Whitespace()];
            prev.Comma = comma;
        }
        var kv = CreateKeyValue([key], value);
        kv.EndOfLineToken = null;
        inline.Items.Add(new InlineTableItemSyntax(kv));
    }

    static TableSyntax CreateTable(ReadOnlySpan<string> tablePath) =>
        new(CreateKeySyntax(tablePath));

    static KeyValueSyntax CreateKeyValue(ReadOnlySpan<string> keyPath, object value) =>
        new(CreateKeySyntax(keyPath), CreateValueSyntax(value));

    static KeySyntax CreateKeySyntax(ReadOnlySpan<string> segments)
    {
        var key = new KeySyntax { Key = CreateKeySegment(segments[0]) };
        for (int i = 1; i < segments.Length; i++)
        {
            key.DotKeys.Add(new DottedKeyItemSyntax {
                Dot = SyntaxFactory.Token(TokenKind.Dot),
                Key = CreateKeySegment(segments[i])
            });
        }
        return key;
    }

    static BareKeyOrStringValueSyntax CreateKeySegment(string segment) =>
        IsBareKey(segment) ? new BareKeySyntax(segment) : new StringValueSyntax(segment);

    static bool IsBareKey(string segment) =>
        segment.Length > 0 &&
        segment.All(ch => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');

    static ValueSyntax CreateValueSyntax(object value) => value switch {
        bool b => new BooleanValueSyntax(b),
        long l => new IntegerValueSyntax(l),
        int i => new IntegerValueSyntax(i),
        double d => new FloatValueSyntax(d),
        string s => new StringValueSyntax(s),
        TomlArray array => CreateArraySyntax(array),
        _ => throw new NotSupportedException($"Unsupported TOML value type '{value.GetType().Name}'.")
    };

    static ArraySyntax CreateArraySyntax(TomlArray array)
    {
        var syntax = new ArraySyntax {
            OpenBracket = SyntaxFactory.Token(TokenKind.OpenBracket),
            CloseBracket = SyntaxFactory.Token(TokenKind.CloseBracket)
        };
        for (int i = 0; i < array.Count; i++)
        {
            var item = new ArrayItemSyntax {
                Value = CreateValueSyntax(array[i] ?? throw new FormatException("TOML arrays cannot contain null."))
            };
            if (i < array.Count - 1)
            {
                var comma = SyntaxFactory.Token(TokenKind.Comma);
                comma.TrailingTrivia = [SyntaxFactory.Whitespace()];
                item.Comma = comma;
            }
            syntax.Items.Add(item);
        }
        return syntax;
    }

    static string[] GetKeyParts(KeySyntax key)
    {
        var parts = new string[1 + key.DotKeys.ChildrenCount];
        parts[0] = ExtractKeySegment(key.Key);
        for (int i = 0; i < key.DotKeys.ChildrenCount; i++)
            parts[i + 1] = ExtractKeySegment(key.DotKeys.GetChild(i)?.Key);
        return parts;
    }

    static string ExtractKeySegment(BareKeyOrStringValueSyntax? segment) => segment switch {
        BareKeySyntax bare => bare.Key?.Text ?? "",
        StringValueSyntax str => str.Value ?? "",
        _ => ""
    };

    static bool PartsEqual(string[] left, ReadOnlySpan<string> right) =>
        left.Length == right.Length && left.AsSpan().SequenceEqual(right, StringComparer.Ordinal);

    static bool IsStrictPrefix(ReadOnlySpan<string> prefix, ReadOnlySpan<string> full) =>
        prefix.Length < full.Length && full[..prefix.Length].SequenceEqual(prefix, StringComparer.Ordinal);

    static string[] Append(string[] prefix, string segment) => [.. prefix, segment];

    static bool TomlValuesEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.GetType() != right.GetType()) return false;

        if (left is TomlTable lt && right is TomlTable rt)
        {
            if (lt.Count != rt.Count) return false;
            foreach (var (key, value) in lt)
                if (!rt.TryGetValue(key, out var other) || !TomlValuesEqual(value, other)) return false;
            return true;
        }

        if (left is TomlArray la && right is TomlArray ra)
        {
            if (la.Count != ra.Count) return false;
            for (int i = 0; i < la.Count; i++)
                if (!TomlValuesEqual(la[i], ra[i])) return false;
            return true;
        }

        return Equals(left, right);
    }
}
