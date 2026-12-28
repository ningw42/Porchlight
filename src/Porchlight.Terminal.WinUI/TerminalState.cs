namespace Porchlight.Terminal.WinUI;

public readonly record struct TerminalGridSize
{
    public int Rows { get; }
    public int Columns { get; }

    public TerminalGridSize(int rows, int columns)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, ushort.MaxValue);
        Rows = rows;
        Columns = columns;
    }
}

public readonly record struct TerminalCellSize(uint WidthPx, uint HeightPx);
public readonly record struct TerminalCursor(int Column, int Row, bool IsVisible, bool IsPendingWrap);
public enum TerminalActiveScreen : byte { Primary, Alternate }
public enum TerminalInputMode { Disabled, Vt, Win32WhenRequested }

[Flags]
public enum TerminalInputModes : uint
{
    None = 0, ApplicationCursor = 1, ApplicationKeypad = 2, BracketedPaste = 4,
    FocusReporting = 8, MouseTracking = 16, Win32Input = 32
}

public readonly record struct TerminalState(
    TerminalGridSize GridSize, TerminalCursor Cursor, TerminalActiveScreen ActiveScreen,
    bool RenderHold, uint KittyKeyboardFlags, TerminalInputModes InputModes,
    ulong TotalRows, ulong ScrollOffset, TerminalCellSize CellSize, ulong Revision);
