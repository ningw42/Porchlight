using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Porchlight.Terminal.WinUI;

[StructLayout(LayoutKind.Sequential)]
public readonly record struct TerminalRgb(byte R, byte G, byte B);
public enum TerminalCursorStyle : byte { Block, Bar, Underline, BlockHollow }
public enum TerminalScrollbarVisibility { Visible, Hidden }
public sealed record TerminalFont(string? Family = null, float SizeDip = 14, ushort Weight = 400);

public sealed record TerminalAppearance
{
    public TerminalFont Font { get; init; } = new();
    public TerminalRgb Foreground { get; init; } = new(204, 204, 204);
    public TerminalRgb Background { get; init; } = new(12, 12, 12);
    public TerminalRgb Cursor { get; init; } = new(255, 255, 255);
    public TerminalRgb Selection { get; init; } = new(38, 79, 120);
    public TerminalCursorStyle DefaultCursorStyle { get; init; }
    public ImmutableArray<TerminalRgb> Palette { get; init; } = [];
    public uint ScrollbackRows { get; init; } = 10_000;
    public bool DisableScrollback { get; init; }

    public bool Equals(TerminalAppearance? other) => other is not null && Font == other.Font
        && Foreground == other.Foreground && Background == other.Background && Cursor == other.Cursor && Selection == other.Selection
        && DefaultCursorStyle == other.DefaultCursorStyle && ScrollbackRows == other.ScrollbackRows
        && DisableScrollback == other.DisableScrollback && Palette.AsSpan().SequenceEqual(other.Palette.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(HashCode.Combine(Font, Foreground, Background, Cursor, Selection, DefaultCursorStyle, ScrollbackRows, DisableScrollback));
        hash.AddBytes(MemoryMarshal.AsBytes(Palette.AsSpan()));
        return hash.ToHashCode();
    }
}
