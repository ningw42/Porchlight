using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.UI.TextServices;
using static Porchlight.Terminal.WinUI.NativeMethods;
using static Windows.Win32.UI.TextServices.TF_DA_ATTR_INFO;

namespace Porchlight.Terminal.WinUI;

// The edit cookie and all ranges are valid only during this granted session.
internal sealed class TsfEdit(ITfContext context, uint cookie)
{
    private int Length
    {
        get
        {
            context.GetEnd(cookie, out var end);
            ((ITfRangeACP)end).GetExtent(out int length, out _);
            return length;
        }
    }

    private ITfRange Range(int count)
    {
        ((ITfContextOwnerServices)context).CreateRange(0, count, out var range);
        return range;
    }

    internal TransitoryDocument Read()
    {
        int length = Length;
        var document = Range(length);
        string text = string.Create(length, document, (buffer, range) =>
        {
            range.GetText(cookie, 0, buffer, out uint read);
            if (read != buffer.Length) throw new COMException();
        });
        var selections = new TF_SELECTION[1];
        context.GetSelection(cookie, PInvoke.TF_DEFAULT_SELECTION, selections, out uint fetched);
        if (fetched != 1) throw new COMException();
        var (start, end) = Extent(selections[0].range);
        var style = selections[0].style;
        var active = style.ase switch
        {
            TfActiveSelEnd.TF_AE_START => ActiveEnd.Start,
            TfActiveSelEnd.TF_AE_NONE => ActiveEnd.None,
            _ => ActiveEnd.End
        };
        var ranges = new List<(int, int)>();
        foreach (var span in Values(document, PInvoke.GUID_PROP_COMPOSING))
            if (span.Value != 0) ranges.Add((span.Start, span.End));
        var clauses = new List<PreeditClause>();
        foreach (var span in Values(document, PInvoke.GUID_PROP_ATTRIBUTE))
            clauses.Add(new() { Start = (uint)span.Start, End = (uint)span.End, Style = Resolve((uint)span.Value) });
        return new(text, [.. ranges], new(start, end, active, style.fInterimChar), [.. clauses]);
    }

    private static (int Start, int End) Extent(ITfRange range)
    {
        ((ITfRangeACP)range).GetExtent(out int start, out int count);
        return (start, start + count);
    }

    private IEnumerable<(int Start, int End, int Value)> Values(ITfRange document, Guid key)
    {
        context.GetProperty(key, out var property);
        property.EnumRanges(cookie, out var ranges, document);
        var next = new ITfRange[1];
        while (true)
        {
            ranges.Next(1, next, out uint fetched);
            if (fetched == 0) yield break;
            property.GetValue(cookie, next[0], out var value);
            var (start, end) = Extent(next[0]);
            if (end > start && value is int number) yield return (start, end, number);
        }
    }

    private ITfCategoryMgr? categories;
    private ITfDisplayAttributeMgr? attributes;

    private ClauseStyle Resolve(uint atom)
    {
        if (atom == 0) return ClauseStyle.Input; // TF_INVALID_GUIDATOM
        try
        {
            categories ??= WinUITsfPlatform.Create<ITfCategoryMgr>(PInvoke.CLSID_TF_CategoryMgr);
            attributes ??= WinUITsfPlatform.Create<ITfDisplayAttributeMgr>(PInvoke.CLSID_TF_DisplayAttributeMgr);
            categories.GetGUID(atom, out var guid);
            if (guid == Guid.Empty) return ClauseStyle.Input;
            attributes.GetDisplayAttributeInfo(guid, out var info, out _);
            if (info is null) return ClauseStyle.Input;
            info.GetAttributeInfo(out var attribute);
            return attribute.bAttr switch
            {
                TF_ATTR_TARGET_CONVERTED => ClauseStyle.TargetConverted,
                TF_ATTR_CONVERTED => ClauseStyle.Converted,
                TF_ATTR_TARGET_NOTCONVERTED => ClauseStyle.TargetUnconverted,
                TF_ATTR_INPUT_ERROR => ClauseStyle.Error,
                TF_ATTR_FIXEDCONVERTED => ClauseStyle.Fixed,
                _ => ClauseStyle.Input
            };
        }
        catch (Exception error) when (ICompositionPlatform.InteropFailure(error))
        {
            // An unknown optional display attribute must not discard the text.
            return ClauseStyle.Input;
        }
    }

    internal int DeletePrefix(int count)
    {
        int before = Length;
        Range(count).SetText(cookie, 0, "", 0);
        return before - Length;
    }

    internal void Erase()
    {
        if (Length is > 0 and var count) Range(count).SetText(cookie, 0, "", 0);
    }
}
