namespace Porchlight.Multiplexer;

public readonly record struct TerminalColor(byte R, byte G, byte B);

public sealed record CellPixels
{
    public int Width { get; }
    public int Height { get; }

    public CellPixels(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
    }
}

public sealed record TerminalDisplay(TerminalColor Foreground, TerminalColor Background, TerminalColor Cursor, CellPixels? Cell = null);
