using System.Text;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Porchlight.Core.Configuration;

/// Two-phase CST patcher for Tomlyn's lossless DocumentSyntax:
/// Phase 1 (PrepareSection) diffs Encode(before) vs Encode(after) and pre-builds all new syntax
/// nodes without mutating or cloning the document, ensuring transactional rollback on failure.
/// Phase 2 (Apply) patches only the touched leaves/table-arrays in place in O(changed leaves).
internal static class TomlDocumentPatcher
{
    static readonly TomlTable EmptyTable = new();

    internal sealed class PreparedPatch(List<PatchOp> ops)
    {
        internal readonly List<PatchOp> Ops = ops;
    }

    internal abstract record PatchOp;
    sealed record RemoveLeafOp(string[] Path) : PatchOp;
    sealed record SetValueOp(string[] Path, ValueSyntax Value) : PatchOp;
    sealed record SetArrayOp(string[] Path, TomlArray? Before, TomlArray After, ValueSyntax[] Elements) : PatchOp;
    sealed record SetTableArrayOp(string[] Path, TomlTableArray? Before, TomlTableArray After, PreparedTableEntry[] Entries) : PatchOp;

    sealed record PreparedField(string Key, ValueSyntax? SingleValue, TomlArray? ArrayAfter, ValueSyntax[]? ArrayElements);
    sealed record PreparedTableEntry(PreparedField[] Fields);

    readonly record struct KeyValueLocation(SyntaxList<KeyValueSyntax> OwnerList, int Index, KeyValueSyntax KeyValue, TableSyntaxBase? OwnerTable);
    sealed record InlineLocation(InlineTableSyntax OwnerInline, int Index, InlineTableItemSyntax Item, InlineLocation? ParentInline, KeyValueLocation RootKeyValue);

    // Tomlyn may omit bad tokens from its recovery tree. Only isolate errors inside recognized
    // section tables when the other sections parse and we can reproduce the exact input.
    public static (DocumentSyntax Syntax, TomlTable Model, string? Key)? IsolateSection(string text, DocumentSyntax parsed, string section)
    {
        var tables = parsed.Tables.ToArray();
        var clean = new StringBuilder(text);
        var blocks = new Stack<string>();
        string? key = null;
        for (int i = tables.Length - 1; i >= 0; i--)
        {
            var table = tables[i];
            if (ExtractKeySegment(table.Name?.Key) != section) continue;
            int start = table.Span.Start.Offset;
            int end = i + 1 == tables.Length ? text.Length : tables[i + 1].Span.Start.Offset;
            if (start < 0 || end <= start || end > text.Length) return null;
            var error = parsed.Diagnostics.FirstOrDefault(d => d.Span.Start.Offset >= start && d.Span.Start.Offset <= end);
            end = FindSectionBoundary(text, parsed, table, end, section);
            blocks.Push(text[start..end]);
            if (error != null && table.Items.LastOrDefault(item => item.Span.Start.Offset <= error.Span.Start.Offset)?.Key is { } name)
                key = $"{name.ToString().Trim()}: ";
            // Array headers reserve independent table slots even for duplicate declarations.
            clean.Remove(start, end - start).Insert(start, $"[[{section}]]\n");
        }
        if (blocks.Count == 0) return null;
        string remaining = clean.ToString();
        var syntax = SyntaxParser.Parse(remaining);
        if (syntax.HasErrors) return null;
        foreach (var table in syntax.Tables)
        {
            if (ExtractKeySegment(table.Name?.Key) != section) continue;
            if (!blocks.TryPop(out string? raw)) return null;
            // Use a real token, not trailing trivia: appending a new section must see whether
            // this block ends with a newline. The blocked section is never patched.
            table.OpenBracket = table.CloseBracket = null;
            table.Name = null;
            table.EndOfLineToken = new SyntaxToken(TokenKind.Eof, raw);
        }
        if (syntax.ToString() != text) return null;
        return (syntax, TomlSerializer.Deserialize<TomlTable>(remaining)!, key);
    }

    // An unfinished value can swallow later headers. Keep swallowed siblings in this
    // opaque block, but return other sections to the strict parse. A line inside a
    // well-formed multiline value isn't a header, even if it looks like [terminal].
    static int FindSectionBoundary(string text, DocumentSyntax parsed, TableSyntaxBase table, int end, string section)
    {
        int start = table.Span.Start.Offset;
        var source = text.AsSpan(start, end - start);
        foreach (var range in source.Split('\n'))
        {
            if (range.Start.Value == 0 || !source[range].TrimStart(" \t").StartsWith("[")) continue;
            int line = start + range.Start.Value;
            var item = table.Items.FirstOrDefault(kv => kv.Span.Start.Offset < line && kv.Span.End.Offset >= line);
            if (item != null && !parsed.Diagnostics.Any(d => d.Span.Start.Offset >= item.Span.Start.Offset &&
                d.Span.Start.Offset <= item.Span.End.Offset)) continue;
            var header = SyntaxParser.Parse(source[range].ToString()).Tables.FirstOrDefault();
            if (ExtractKeySegment(header?.Name?.Key) != section) return line;
        }
        return end;
    }

    public static PreparedPatch PrepareSection(string sectionName, TomlTable beforeEncoded, TomlTable afterEncoded)
    {
        var ops = new List<PatchOp>();
        if (!TomlValuesEqual(beforeEncoded, afterEncoded))
            CollectOps([sectionName], beforeEncoded, afterEncoded, ops);
        return new PreparedPatch(ops);
    }

    public static void Apply(DocumentSyntax document, PreparedPatch patch)
    {
        foreach (var op in patch.Ops)
        {
            switch (op)
            {
                case RemoveLeafOp remove:
                    RemoveLeaf(document, remove.Path);
                    break;
                case SetValueOp setValue:
                    SetValueLeaf(document, setValue.Path, setValue.Value);
                    break;
                case SetArrayOp setArray:
                    SetArrayLeaf(document, setArray.Path, setArray.Before, setArray.After, setArray.Elements);
                    break;
                case SetTableArrayOp setTableArray:
                    SetTableArrayLeaf(document, setTableArray.Path, setTableArray.Before, setTableArray.After, setTableArray.Entries);
                    break;
            }
        }
    }

    static void CollectOps(string[] prefix, TomlTable before, TomlTable after, List<PatchOp> ops)
    {
        foreach (var (key, beforeVal) in before)
        {
            if (after.ContainsKey(key)) continue;
            var path = Append(prefix, key);
            if (beforeVal is TomlTable beforeSub)
                CollectOps(path, beforeSub, EmptyTable, ops);
            else
                ops.Add(new RemoveLeafOp(path));
        }

        foreach (var (key, afterVal) in after)
        {
            var path = Append(prefix, key);
            if (before.TryGetValue(key, out var beforeVal))
            {
                if (TomlValuesEqual(beforeVal, afterVal)) continue;

                if (beforeVal is TomlTable beforeSub && afterVal is TomlTable afterSub)
                {
                    CollectOps(path, beforeSub, afterSub, ops);
                }
                else if (beforeVal is TomlTable oldSub)
                {
                    CollectOps(path, oldSub, EmptyTable, ops);
                    ops.Add(PrepareSetOp(path, null, afterVal));
                }
                else if (afterVal is TomlTable newSub)
                {
                    ops.Add(new RemoveLeafOp(path));
                    CollectOps(path, EmptyTable, newSub, ops);
                }
                else
                {
                    ops.Add(PrepareSetOp(path, beforeVal, afterVal));
                }
            }
            else
            {
                if (afterVal is TomlTable afterSub)
                    CollectOps(path, EmptyTable, afterSub, ops);
                else
                    ops.Add(PrepareSetOp(path, null, afterVal));
            }
        }
    }

    static PatchOp PrepareSetOp(string[] path, object? beforeVal, object afterVal) => afterVal switch {
        TomlArray afterArray => new SetArrayOp(path, beforeVal as TomlArray, afterArray, PrepareArrayElements(afterArray)),
        TomlTableArray afterTableArray => new SetTableArrayOp(path, beforeVal as TomlTableArray, afterTableArray, PrepareTableArrayEntries(afterTableArray)),
        _ => new SetValueOp(path, CreateValueSyntax(afterVal))
    };

    static ValueSyntax[] PrepareArrayElements(TomlArray array)
    {
        var elements = new ValueSyntax[array.Count];
        for (int i = 0; i < array.Count; i++)
            elements[i] = CreateValueSyntax(array[i] ?? throw new FormatException("TOML arrays cannot contain null."));
        return elements;
    }

    static PreparedTableEntry[] PrepareTableArrayEntries(TomlTableArray tableArray)
    {
        var entries = new PreparedTableEntry[tableArray.Count];
        for (int i = 0; i < tableArray.Count; i++)
        {
            var table = tableArray[i] ?? throw new FormatException("TOML table arrays cannot contain null.");
            var fields = new PreparedField[table.Count];
            int f = 0;
            foreach (var (key, val) in table)
            {
                fields[f++] = val is TomlArray arr
                    ? new PreparedField(key, null, arr, PrepareArrayElements(arr))
                    : new PreparedField(key, CreateValueSyntax(val), null, null);
            }
            entries[i] = new PreparedTableEntry(fields);
        }
        return entries;
    }

    static void SetArrayLeaf(DocumentSyntax document, string[] path, TomlArray? beforeArray, TomlArray afterArray, ValueSyntax[] elements)
    {
        if (TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
        {
            var target = inlineLoc?.Item.KeyValue ?? kvLoc!.Value.KeyValue;
            if (target.Value is ArraySyntax existingArray && beforeArray != null && existingArray.Items.ChildrenCount == beforeArray.Count)
            {
                PatchArraySyntax(existingArray, beforeArray, afterArray, elements);
                return;
            }
        }
        SetValueLeaf(document, path, BuildArraySyntax(elements));
    }

    static void SetValueLeaf(DocumentSyntax document, string[] path, ValueSyntax newValue)
    {
        if (TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
        {
            var target = inlineLoc?.Item.KeyValue ?? kvLoc!.Value.KeyValue;
            if (target.Value != null)
                CopyEdgeTrivia(target.Value, newValue);
            target.Value = newValue;
            return;
        }

        // Remove any competing [[path]] table array before adding a key-value at path.
        RemoveTableArrays(document, path);
        InsertKeyValue(document, path, newValue);
    }

    static void SetTableArrayLeaf(DocumentSyntax document, string[] path, TomlTableArray? before, TomlTableArray after, PreparedTableEntry[] entries)
    {
        if (after.Count == 0)
        {
            RemoveTableArrays(document, path);
            SetValueLeaf(document, path, BuildArraySyntax([]));
            return;
        }

        // If an inline table ancestor owns this path, TOML forbids external [[table.array]] headers.
        for (int len = path.Length - 1; len >= 1; len--)
        {
            if (TryFindInlineTable(document, path[..len]) is { } existingInline)
            {
                var inlineArray = BuildInlineTableArraySyntax(entries);
                if (TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
                {
                    var target = inlineLoc?.Item.KeyValue ?? kvLoc!.Value.KeyValue;
                    if (target.Value != null) CopyEdgeTrivia(target.Value, inlineArray);
                    target.Value = inlineArray;
                }
                else
                {
                    InsertIntoInlineTable(existingInline, path[len..], inlineArray);
                }
                return;
            }
        }

        // Remove any competing scalar/array key-value at path (e.g. previously empty rules = []).
        if (TryFindLeaf(document, path, out var existingKv, out var existingInlineLoc))
            RemoveFoundLeaf(document, existingKv, existingInlineLoc);

        var existingArrays = FindTableArrays(document, path);
        int shared = Math.Min(existingArrays.Count, entries.Length);

        for (int i = 0; i < shared; i++)
        {
            var beforeEntry = before != null && i < before.Count ? before[i] : null;
            PatchTableArrayEntry(existingArrays[i], beforeEntry, after[i], entries[i]);
        }

        for (int i = existingArrays.Count; i < entries.Length; i++)
        {
            PrepareDocumentForNewTable(document);
            var tableArray = new TableArraySyntax(CreateKeySyntax(path));
            foreach (var field in entries[i].Fields)
                tableArray.Items.Add(CreateKeyValue([field.Key], MaterializeFieldValue(field)));
            document.Tables.Add(tableArray);
        }

        for (int i = existingArrays.Count - 1; i >= entries.Length; i--)
            RemoveTableNode(document, existingArrays[i]);
    }

    static void PatchTableArrayEntry(TableArraySyntax target, TomlTable? before, TomlTable after, PreparedTableEntry prepared)
    {
        if (before != null)
        {
            foreach (var (key, _) in before)
            {
                if (after.ContainsKey(key)) continue;
                if (SearchKeyValues(target.Items, target, [key], out var loc, out var inlineLoc))
                    RemoveFoundLeaf(null, loc, inlineLoc);
            }
        }

        foreach (var field in prepared.Fields)
        {
            var afterVal = after[field.Key];
            if (before != null && before.TryGetValue(field.Key, out var beforeVal) && TomlValuesEqual(beforeVal, afterVal))
                continue;

            if (SearchKeyValues(target.Items, target, [field.Key], out var kvLoc, out var inlineLoc))
            {
                var kv = inlineLoc?.Item.KeyValue ?? kvLoc!.Value.KeyValue;
                if (kv.Value is ArraySyntax existingArr && field.ArrayAfter != null && field.ArrayElements != null &&
                    before != null && before.TryGetValue(field.Key, out var prevArrObj) && prevArrObj is TomlArray prevArr &&
                    existingArr.Items.ChildrenCount == prevArr.Count)
                {
                    PatchArraySyntax(existingArr, prevArr, field.ArrayAfter, field.ArrayElements);
                }
                else
                {
                    var newVal = MaterializeFieldValue(field);
                    if (kv.Value != null) CopyEdgeTrivia(kv.Value, newVal);
                    kv.Value = newVal;
                }
            }
            else
            {
                EnsureTrailingNewLine(target);
                target.Items.Add(CreateKeyValue([field.Key], MaterializeFieldValue(field)));
            }
        }
    }

    static ValueSyntax MaterializeFieldValue(PreparedField field) =>
        field.SingleValue ?? BuildArraySyntax(field.ArrayElements!);

    static ArraySyntax BuildInlineTableArraySyntax(PreparedTableEntry[] entries)
    {
        var tables = new ValueSyntax[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            var fields = entries[i].Fields;
            var kvs = new KeyValueSyntax[fields.Length];
            for (int f = 0; f < fields.Length; f++)
                kvs[f] = CreateInlineKeyValue([fields[f].Key], MaterializeFieldValue(fields[f]));
            tables[i] = new InlineTableSyntax(kvs);
        }
        return BuildArraySyntax(tables);
    }

    static void InsertKeyValue(DocumentSyntax document, string[] path, ValueSyntax newValue)
    {
        var tablePath = path[..^1];
        var leafKey = path[^1];

        // 1. Existing standard [table] matching tablePath exactly.
        if (FindExactTable(document, tablePath) is { } existingTable)
        {
            EnsureTrailingNewLine(existingTable);
            existingTable.Items.Add(CreateKeyValue([leafKey], newValue));
            return;
        }

        // 2. Existing inline table at tablePath or any strict ancestor prefix.
        for (int len = tablePath.Length; len >= 1; len--)
        {
            if (TryFindInlineTable(document, tablePath[..len]) is { } existingInline)
            {
                InsertIntoInlineTable(existingInline, path[len..], newValue);
                return;
            }
        }

        // 3. Existing top-level dotted key under tablePath[0].
        if (HasDottedPrefix(document.KeyValues, [tablePath[0]]))
        {
            EnsureTrailingNewLine(document.KeyValues);
            document.KeyValues.Add(CreateKeyValue(path, newValue));
            return;
        }

        // 4. Existing parent [table] that already defines subtable via dotted keys.
        for (int len = tablePath.Length - 1; len >= 1; len--)
        {
            if (FindExactTable(document, tablePath[..len]) is { } parentTable &&
                HasDottedPrefix(parentTable.Items, tablePath[len..]))
            {
                EnsureTrailingNewLine(parentTable);
                parentTable.Items.Add(CreateKeyValue(path[len..], newValue));
                return;
            }
        }

        // 5. Append a new standard [table] at the end of the document, preserving EOF / comments-only trivia.
        PrepareDocumentForNewTable(document);
        var table = new TableSyntax(CreateKeySyntax(tablePath));
        table.Items.Add(CreateKeyValue([leafKey], newValue));
        document.Tables.Add(table);
    }

    static void PatchArraySyntax(ArraySyntax target, TomlArray before, TomlArray after, ValueSyntax[] preparedElements)
    {
        var oldItems = new ArrayItemSyntax[target.Items.ChildrenCount];
        for (int i = 0; i < oldItems.Length; i++)
            oldItems[i] = target.Items.GetChild(i)!;

        var used = new bool[oldItems.Length];
        var nextItems = new ArrayItemSyntax[after.Count];
        for (int i = 0; i < after.Count; i++)
        {
            int match = -1;
            for (int j = 0; j < before.Count; j++)
            {
                if (!used[j] && TomlValuesEqual(before[j], after[i])) { match = j; break; }
            }
            if (match >= 0)
            {
                used[match] = true;
                nextItems[i] = oldItems[match];
            }
            else
            {
                nextItems[i] = new ArrayItemSyntax { Value = preparedElements[i] };
            }
        }

        while (target.Items.ChildrenCount > 0)
            target.Items.RemoveChildAt(target.Items.ChildrenCount - 1);

        for (int i = 0; i < nextItems.Length; i++)
        {
            var item = nextItems[i];
            if (i < nextItems.Length - 1)
            {
                if (item.Comma == null)
                {
                    item.Comma = SyntaxFactory.Token(TokenKind.Comma);
                    if (item.Value != null && LastToken(item.Value) is { TrailingTrivia: { Count: > 0 } moved } valueLast)
                    {
                        item.Comma.TrailingTrivia = [.. moved];
                        valueLast.TrailingTrivia = null;
                    }
                }
                var trailing = item.Comma.TrailingTrivia ??= [];
                if (trailing.Count == 0)
                    trailing.Add(SyntaxFactory.Whitespace());
                else if (!HasNewLineAfterLastComment(trailing))
                    trailing.Add(SyntaxFactory.NewLineTrivia());
            }
            else if (item.Comma != null)
            {
                var trailing = item.Comma.TrailingTrivia;
                if (trailing?.Any(t => t.Kind == TokenKind.Comment) == true)
                {
                    if (!HasNewLineAfterLastComment(trailing)) trailing.Add(SyntaxFactory.NewLineTrivia());
                }
                else
                {
                    item.Comma = null;
                }
            }
            else if (item.Value != null && LastToken(item.Value) is { TrailingTrivia: { Count: > 0 } valTrail } &&
                !HasNewLineAfterLastComment(valTrail))
            {
                valTrail.Add(SyntaxFactory.NewLineTrivia());
            }
            target.Items.Add(item);
        }
    }

    static bool HasNewLineAfterLastComment(List<SyntaxTrivia> trivia)
    {
        for (int i = trivia.Count - 1; i >= 0; i--)
        {
            if (trivia[i].Kind == TokenKind.NewLine) return true;
            if (trivia[i].Kind == TokenKind.Comment) return false;
        }
        return true;
    }

    static void RemoveLeaf(DocumentSyntax document, string[] path)
    {
        RemoveTableArrays(document, path);
        if (TryFindLeaf(document, path, out var kvLoc, out var inlineLoc))
            RemoveFoundLeaf(document, kvLoc, inlineLoc);
    }

    static void RemoveFoundLeaf(DocumentSyntax? document, KeyValueLocation? kvLoc, InlineLocation? inlineLoc)
    {
        if (inlineLoc is { } inline)
            RemoveInlineItem(document, inline);
        else if (kvLoc is { } kv)
            RemoveKeyValue(document, kv);
    }

    static void RemoveInlineItem(DocumentSyntax? document, InlineLocation loc)
    {
        var items = loc.OwnerInline.Items;
        items.RemoveChildAt(loc.Index);
        if (items.ChildrenCount > 0)
        {
            if (items.GetChild(items.ChildrenCount - 1) is { } last)
                last.Comma = null;
            return;
        }

        if (loc.ParentInline is { } parent)
            RemoveInlineItem(document, parent);
        else
            RemoveKeyValue(document, loc.RootKeyValue);
    }

    static void RemoveKeyValue(DocumentSyntax? document, KeyValueLocation loc)
    {
        var trailingComments = ExtractCommentTrivia(loc.KeyValue.EndOfLineToken?.TrailingTrivia);
        if (trailingComments.Count > 0)
        {
            if (loc.Index > 0 && loc.OwnerList.GetChild(loc.Index - 1) is { } prevKv)
                AppendTriviaToNodeEnd(prevKv, trailingComments);
            else if (loc.OwnerTable?.EndOfLineToken is { } headerEol)
                AppendTrivia(headerEol, trailingComments);
            else if (document != null)
                AppendLeadingTrivia(document, trailingComments);
        }

        loc.OwnerList.RemoveChildAt(loc.Index);

        if (document != null && loc.OwnerTable is TableSyntax table && table.Items.ChildrenCount == 0)
            RemoveTableNode(document, table);
    }

    static void RemoveTableArrays(DocumentSyntax document, ReadOnlySpan<string> path)
    {
        var matches = FindTableArrays(document, path);
        for (int i = matches.Count - 1; i >= 0; i--)
            RemoveTableNode(document, matches[i]);
    }

    static void RemoveTableNode(DocumentSyntax document, TableSyntaxBase table)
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
        if (table.Items.ChildrenCount > 0 && table.Items.GetChild(table.Items.ChildrenCount - 1) is { } lastItem)
            preserved.AddRange(ExtractCommentTrivia(lastItem.EndOfLineToken?.TrailingTrivia));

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

    static List<TableArraySyntax> FindTableArrays(DocumentSyntax document, ReadOnlySpan<string> path)
    {
        var result = new List<TableArraySyntax>();
        for (int i = 0; i < document.Tables.ChildrenCount; i++)
        {
            if (document.Tables.GetChild(i) is TableArraySyntax ta && ta.Name != null &&
                PartsEqual(GetKeyParts(ta.Name), path))
                result.Add(ta);
        }
        return result;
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

    static bool SearchKeyValues(SyntaxList<KeyValueSyntax> list, TableSyntaxBase? ownerTable, ReadOnlySpan<string> path,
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

    static void InsertIntoInlineTable(InlineTableSyntax inline, ReadOnlySpan<string> relativePath, ValueSyntax value)
    {
        KeyValueSyntax newKv = relativePath.Length == 1 || InlineHasDottedPrefix(inline, relativePath[..^1])
            ? CreateInlineKeyValue(relativePath, value)
            : CreateInlineKeyValue([relativePath[0]], BuildNestedInlineTable(relativePath[1..], value));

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

    static InlineTableSyntax BuildNestedInlineTable(ReadOnlySpan<string> path, ValueSyntax value)
    {
        var kv = path.Length == 1
            ? CreateInlineKeyValue(path, value)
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

    static KeyValueSyntax CreateKeyValue(ReadOnlySpan<string> keyPath, ValueSyntax value) =>
        new(CreateKeySyntax(keyPath), value);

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
        TomlArray array => BuildArraySyntax(PrepareArrayElements(array)),
        TomlTableArray tableArray => BuildInlineTableArraySyntax(PrepareTableArrayEntries(tableArray)),
        TomlTable table => CreateInlineTableSyntax(table),
        _ => CreateScalarSyntax(value)
    };

    static ValueSyntax CreateScalarSyntax(object value)
    {
        var wrapper = new TomlTable { ["v"] = value };
        string text;
        try
        {
            text = TomlSerializer.Serialize(wrapper);
        }
        catch (Exception ex) when (ex is TomlException or InvalidOperationException or ArgumentException)
        {
            throw new NotSupportedException($"Unsupported TOML value type '{value.GetType().Name}'.", ex);
        }
        var parsed = SyntaxParser.Parse(text);
        if (parsed.HasErrors || parsed.KeyValues.ChildrenCount != 1 || parsed.KeyValues.GetChild(0) is not { Value: { } syntax } kv)
            throw new NotSupportedException($"Unsupported TOML scalar value type '{value.GetType().Name}'.");
        kv.Value = null;
        if (FirstToken(syntax) is { } first) first.LeadingTrivia = null;
        if (LastToken(syntax) is { } last) last.TrailingTrivia = null;
        return syntax;
    }

    static ArraySyntax BuildArraySyntax(ValueSyntax[] elements)
    {
        var syntax = new ArraySyntax {
            OpenBracket = SyntaxFactory.Token(TokenKind.OpenBracket),
            CloseBracket = SyntaxFactory.Token(TokenKind.CloseBracket)
        };
        for (int i = 0; i < elements.Length; i++)
        {
            var item = new ArrayItemSyntax { Value = elements[i] };
            if (i < elements.Length - 1)
            {
                var comma = SyntaxFactory.Token(TokenKind.Comma);
                comma.TrailingTrivia = [SyntaxFactory.Whitespace()];
                item.Comma = comma;
            }
            syntax.Items.Add(item);
        }
        return syntax;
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
