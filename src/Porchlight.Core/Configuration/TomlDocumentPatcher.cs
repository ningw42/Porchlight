using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Syntax;

namespace Porchlight.Core.Configuration;

/// Patches leaf diffs between Encode(before) and Encode(after) directly into Tomlyn's lossless
/// DocumentSyntax CST so untouched tables, blocked sections, comments inside arrays (unchanged or
/// edited), comments-only files, inline tables, literal quoting, and unterminated EOF comments survive.
internal static class TomlDocumentPatcher
{
    static readonly TomlTable EmptyTable = new();

    readonly record struct KeyValueLocation(SyntaxList<KeyValueSyntax> OwnerList, int Index, KeyValueSyntax KeyValue, TableSyntax? OwnerTable);
    sealed record InlineLocation(InlineTableSyntax OwnerInline, int Index, InlineTableItemSyntax Item, InlineLocation? ParentInline, KeyValueLocation RootKeyValue);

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
                    SetLeaf(document, path, null, afterVal);
                }
                else if (afterVal is TomlTable newSub)
                {
                    RemoveLeaf(document, path);
                    PatchTableDiff(document, path, EmptyTable, newSub);
                }
                else
                {
                    SetLeaf(document, path, beforeVal, afterVal);
                }
            }
            else
            {
                if (afterVal is TomlTable afterSub)
                    PatchTableDiff(document, path, EmptyTable, afterSub);
                else
                    SetLeaf(document, path, null, afterVal);
            }
        }
    }

    static void SetLeaf(DocumentSyntax document, string[] path, object? beforeValue, object value)
    {
        if (TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
        {
            var target = inlineLoc?.Item.KeyValue ?? kvLoc!.Value.KeyValue;
            var oldValue = target.Value;
            if (oldValue is ArraySyntax existingArray && beforeValue is TomlArray beforeArray && value is TomlArray afterArray &&
                existingArray.Items.ChildrenCount == beforeArray.Count)
            {
                PatchArraySyntax(existingArray, beforeArray, afterArray);
                return;
            }
            var newValue = CreateValueSyntax(value);
            if (oldValue != null)
                CopyEdgeTrivia(oldValue, newValue);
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

        // 2. Existing inline table at tablePath or any strict ancestor prefix
        // (TOML 1.0 forbids reopening an inline table externally via [table.sub]).
        for (int len = tablePath.Length; len >= 1; len--)
        {
            if (TryFindInlineTable(document, tablePath[..len]) is { } existingInline)
            {
                InsertIntoInlineTable(existingInline, path[len..], value);
                return;
            }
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

    static void PatchArraySyntax(ArraySyntax target, TomlArray before, TomlArray after)
    {
        var oldItems = new ArrayItemSyntax[target.Items.ChildrenCount];
        for (int i = 0; i < oldItems.Length; i++)
            oldItems[i] = target.Items.GetChild(i)!;

        bool multiline = ArrayIsMultiline(target, oldItems);
        string indent = ExtractArrayIndent(target, oldItems);

        var used = new bool[oldItems.Length];
        var nextItems = new List<ArrayItemSyntax>(after.Count);
        for (int i = 0; i < after.Count; i++)
        {
            int match = -1;
            for (int j = 0; j < before.Count; j++)
            {
                if (!used[j] && TomlValuesEqual(before[j], after[i]))
                {
                    match = j;
                    break;
                }
            }
            if (match >= 0)
            {
                used[match] = true;
                nextItems.Add(oldItems[match]);
            }
            else
            {
                nextItems.Add(new ArrayItemSyntax {
                    Value = CreateValueSyntax(after[i] ?? throw new FormatException("TOML arrays cannot contain null."))
                });
            }
        }

        while (target.Items.ChildrenCount > 0)
            target.Items.RemoveChildAt(target.Items.ChildrenCount - 1);

        for (int i = 0; i < nextItems.Count; i++)
        {
            var item = nextItems[i];
            bool isLast = i == nextItems.Count - 1;
            NormalizeArrayItemTrivia(item, isLast, multiline, indent);
            target.Items.Add(item);
        }
    }

    static void NormalizeArrayItemTrivia(ArrayItemSyntax item, bool isLast, bool multiline, string indent)
    {
        if (!isLast)
        {
            if (item.Comma == null)
            {
                var comma = SyntaxFactory.Token(TokenKind.Comma);
                var valueLast = item.Value != null ? LastToken(item.Value) : null;
                if (valueLast?.TrailingTrivia is { Count: > 0 } moved)
                {
                    comma.TrailingTrivia = [.. moved];
                    valueLast.TrailingTrivia = null;
                }
                else
                {
                    comma.TrailingTrivia = multiline
                        ? CreateNewLineWithIndent(indent)
                        : [SyntaxFactory.Whitespace()];
                }
                item.Comma = comma;
            }

            if (multiline)
            {
                var trailing = item.Comma.TrailingTrivia ??= [];
                if (!TriviaEndsWithNewLine(trailing))
                {
                    if (!TriviaHasIndentAfterLastNewLine(trailing))
                        trailing.Add(SyntaxFactory.NewLineTrivia());
                }
                if (indent.Length > 0 && TriviaEndsWithNewLine(trailing))
                    trailing.Add(new SyntaxTrivia(TokenKind.Whitespaces, indent));
            }
            else if (item.Comma.TrailingTrivia is not { Count: > 0 })
            {
                item.Comma.TrailingTrivia = [SyntaxFactory.Whitespace()];
            }
            return;
        }

        // Last item: keep trailing comma if it carries a comment (valid in TOML 1.0), else clean up.
        if (item.Comma != null)
        {
            bool hasComment = item.Comma.TrailingTrivia?.Any(t => t.Kind == TokenKind.Comment) == true;
            if (hasComment || multiline)
            {
                if (multiline)
                {
                    var trailing = item.Comma.TrailingTrivia ??= [];
                    TrimTrailingIndentAfterNewLine(trailing);
                    if (!TriviaEndsWithNewLine(trailing))
                        trailing.Add(SyntaxFactory.NewLineTrivia());
                }
            }
            else
            {
                item.Comma = null;
            }
        }
        else if (multiline && item.Value != null && LastToken(item.Value) is { } valueLast)
        {
            var trailing = valueLast.TrailingTrivia ??= [];
            TrimTrailingIndentAfterNewLine(trailing);
            if (!TriviaEndsWithNewLine(trailing))
                trailing.Add(SyntaxFactory.NewLineTrivia());
        }
    }

    static bool ArrayIsMultiline(ArraySyntax target, ArrayItemSyntax[] items)
    {
        if (target.OpenBracket?.TrailingTrivia?.Any(t => t.Kind == TokenKind.NewLine) == true)
            return true;
        foreach (var item in items)
        {
            if (item.Comma?.TrailingTrivia?.Any(t => t.Kind == TokenKind.NewLine) == true) return true;
            if (item.Value != null && LastToken(item.Value)?.TrailingTrivia?.Any(t => t.Kind == TokenKind.NewLine) == true) return true;
        }
        return false;
    }

    static string ExtractArrayIndent(ArraySyntax target, ArrayItemSyntax[] items)
    {
        if (ExtractIndentAfterLastNewLine(target.OpenBracket?.TrailingTrivia) is { } openIndent)
            return openIndent;
        foreach (var item in items)
        {
            if (ExtractIndentAfterLastNewLine(item.Comma?.TrailingTrivia) is { } itemIndent)
                return itemIndent;
        }
        return "";
    }

    static string? ExtractIndentAfterLastNewLine(List<SyntaxTrivia>? trivia)
    {
        if (trivia is not { Count: > 0 }) return null;
        for (int i = trivia.Count - 1; i >= 0; i--)
        {
            if (trivia[i].Kind == TokenKind.NewLine)
            {
                string indent = "";
                for (int j = i + 1; j < trivia.Count; j++)
                {
                    if (trivia[j].Kind == TokenKind.Whitespaces) indent += trivia[j].Text;
                    else return null;
                }
                return indent;
            }
        }
        return null;
    }

    static bool TriviaHasIndentAfterLastNewLine(List<SyntaxTrivia> trivia)
    {
        for (int i = trivia.Count - 1; i >= 0; i--)
        {
            if (trivia[i].Kind == TokenKind.NewLine)
                return i < trivia.Count - 1 && trivia[i + 1].Kind == TokenKind.Whitespaces;
            if (trivia[i].Kind != TokenKind.Whitespaces)
                return false;
        }
        return false;
    }

    static void TrimTrailingIndentAfterNewLine(List<SyntaxTrivia> trivia)
    {
        int i = trivia.Count - 1;
        while (i >= 0 && trivia[i].Kind == TokenKind.Whitespaces) i--;
        if (i >= 0 && trivia[i].Kind == TokenKind.NewLine && i < trivia.Count - 1)
            trivia.RemoveRange(i + 1, trivia.Count - 1 - i);
    }

    static List<SyntaxTrivia> CreateNewLineWithIndent(string indent) =>
        indent.Length > 0
            ? [SyntaxFactory.NewLineTrivia(), new SyntaxTrivia(TokenKind.Whitespaces, indent)]
            : [SyntaxFactory.NewLineTrivia()];

    static void RemoveLeaf(DocumentSyntax document, string[] path)
    {
        if (!TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
            return;

        if (inlineLoc is { } inline)
        {
            RemoveInlineItem(document, inline);
            return;
        }

        RemoveKeyValue(document, kvLoc!.Value);
    }

    static void RemoveInlineItem(DocumentSyntax document, InlineLocation loc)
    {
        var items = loc.OwnerInline.Items;
        items.RemoveChildAt(loc.Index);
        if (items.ChildrenCount > 0)
        {
            if (items.GetChild(items.ChildrenCount - 1) is { } last)
                last.Comma = null;
            return;
        }

        // Only remove the immediate enclosing inline entry; remove RootKeyValue only when the outermost inline table empties.
        if (loc.ParentInline is { } parent)
            RemoveInlineItem(document, parent);
        else
            RemoveKeyValue(document, loc.RootKeyValue);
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
                if (SearchInlineTable(inline, path[kvParts.Length..], null, rootLoc, out inlineLocation))
                    return true;
            }
        }
        return false;
    }

    static bool SearchInlineTable(InlineTableSyntax inline, ReadOnlySpan<string> path,
        InlineLocation? parentInline, KeyValueLocation rootLoc, out InlineLocation? inlineLocation)
    {
        inlineLocation = null;
        for (int i = 0; i < inline.Items.ChildrenCount; i++)
        {
            if (inline.Items.GetChild(i) is not { KeyValue.Key: not null } item) continue;
            var parts = GetKeyParts(item.KeyValue.Key);
            var current = new InlineLocation(inline, i, item, parentInline, rootLoc);
            if (PartsEqual(parts, path))
            {
                inlineLocation = current;
                return true;
            }
            if (item.KeyValue.Value is InlineTableSyntax nested && IsStrictPrefix(parts, path) &&
                SearchInlineTable(nested, path[parts.Length..], current, rootLoc, out inlineLocation))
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

    static bool InlineHasDottedPrefix(InlineTableSyntax inline, ReadOnlySpan<string> prefix)
    {
        for (int i = 0; i < inline.Items.ChildrenCount; i++)
        {
            if (inline.Items.GetChild(i) is not { KeyValue.Key: not null } item) continue;
            var parts = GetKeyParts(item.KeyValue.Key);
            if (parts.Length > prefix.Length && IsStrictPrefix(prefix, parts))
                return true;
        }
        return false;
    }

    static void InsertIntoInlineTable(InlineTableSyntax inline, ReadOnlySpan<string> relativePath, object value)
    {
        KeyValueSyntax newKv;
        if (relativePath.Length == 1 || InlineHasDottedPrefix(inline, relativePath[..^1]))
        {
            newKv = CreateInlineKeyValue(relativePath, CreateValueSyntax(value));
        }
        else
        {
            newKv = CreateInlineKeyValue([relativePath[0]], BuildNestedInlineTable(relativePath[1..], value));
        }

        List<SyntaxTrivia>? closingTrivia = null;
        if (inline.Items.ChildrenCount > 0 && inline.Items.GetChild(inline.Items.ChildrenCount - 1) is { } prev)
        {
            if (prev.KeyValue != null && LastToken(prev.KeyValue) is { TrailingTrivia: { Count: > 0 } prevTrail })
            {
                closingTrivia = [.. prevTrail];
                prevTrail.Clear();
            }
            var comma = SyntaxFactory.Token(TokenKind.Comma);
            comma.TrailingTrivia = [SyntaxFactory.Whitespace()];
            prev.Comma = comma;
        }

        if (closingTrivia is { Count: > 0 } && LastToken(newKv) is { } newLast)
            newLast.TrailingTrivia = closingTrivia;

        inline.Items.Add(new InlineTableItemSyntax(newKv));
    }

    static InlineTableSyntax BuildNestedInlineTable(ReadOnlySpan<string> path, object value)
    {
        var kv = path.Length == 1
            ? CreateInlineKeyValue(path, CreateValueSyntax(value))
            : CreateInlineKeyValue([path[0]], BuildNestedInlineTable(path[1..], value));
        return new InlineTableSyntax(kv);
    }

    static KeyValueSyntax CreateInlineKeyValue(ReadOnlySpan<string> keyPath, ValueSyntax value)
    {
        var kv = new KeyValueSyntax(CreateKeySyntax(keyPath), value);
        kv.EndOfLineToken = null;
        return kv;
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
        TomlArray array => CreateArraySyntax(array),
        TomlTableArray tableArray => CreateTableArrayValueSyntax(tableArray),
        TomlTable table => CreateInlineTableSyntax(table),
        _ => CreateScalarSyntax(value)
    };

    static ValueSyntax CreateScalarSyntax(object value)
    {
        var wrapper = new TomlTable { ["v"] = value };
        string text;
        try
        {
            text = Toml.FromModel(wrapper);
        }
        catch (Exception ex) when (ex is TomlException or InvalidOperationException or ArgumentException)
        {
            throw new NotSupportedException($"Unsupported TOML value type '{value.GetType().Name}'.", ex);
        }
        var parsed = Toml.Parse(text);
        if (parsed.HasErrors || parsed.KeyValues.ChildrenCount != 1 || parsed.KeyValues.GetChild(0) is not { Value: { } syntax } kv)
            throw new NotSupportedException($"Unsupported TOML scalar value type '{value.GetType().Name}'.");
        kv.Value = null;
        if (FirstToken(syntax) is { } first) first.LeadingTrivia = null;
        if (LastToken(syntax) is { } last) last.TrailingTrivia = null;
        return syntax;
    }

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

    static ArraySyntax CreateTableArrayValueSyntax(TomlTableArray tableArray)
    {
        var array = new TomlArray();
        foreach (var table in tableArray) array.Add(table);
        return CreateArraySyntax(array);
    }

    static InlineTableSyntax CreateInlineTableSyntax(TomlTable table)
    {
        var kvs = new KeyValueSyntax[table.Count];
        int i = 0;
        foreach (var (key, itemValue) in table)
            kvs[i++] = CreateInlineKeyValue([key], CreateValueSyntax(itemValue));
        return new InlineTableSyntax(kvs);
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

        if (left is TomlTableArray lta && right is TomlTableArray rta)
        {
            if (lta.Count != rta.Count) return false;
            for (int i = 0; i < lta.Count; i++)
                if (!TomlValuesEqual(lta[i], rta[i])) return false;
            return true;
        }

        return Equals(left, right);
    }
}
