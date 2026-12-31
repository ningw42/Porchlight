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
public enum TerminalStreamKind : uint { Empty, VtRepaint, Snapshot }
public enum TerminalPhase : uint { Unopened, PrimingVt, ReadingSnapshot, Ready, Live, Ended, Cancelled }
public enum TerminalInputMode { Disabled, Vt, Win32WhenRequested }

[Flags]
public enum TerminalInputModes : uint
{
    None = 0, ApplicationCursor = 1, ApplicationKeypad = 2, BracketedPaste = 4,
    FocusReporting = 8, MouseTracking = 16, Win32Input = 32, ModifyOtherKeys2 = 64, AutoRepeat = 128
}

public readonly record struct TerminalScrollbar(ulong TotalRows, ulong VisibleRows, ulong Offset, bool IsPinnedToBottom)
{
    public ulong Maximum => TotalRows > VisibleRows ? TotalRows - VisibleRows : 0;
}

public readonly record struct TerminalRestoreProgress(TerminalPhase Phase, ulong SnapshotBytes, ulong RestoredPrimaryRows);

public readonly record struct TerminalState(
    TerminalGridSize GridSize, TerminalCursor Cursor, TerminalActiveScreen ActiveScreen,
    bool RenderHold, uint KittyKeyboardFlags, TerminalInputModes InputModes,
    TerminalScrollbar Scrollbar, TerminalCellSize CellSize, ulong Revision,
    TerminalRestoreProgress Restoration, bool IsMeasured, bool UsedFontFallback, bool HasSelection)
{
    internal uint MappingEpoch { get; init; }
    public TerminalPhase Phase => Restoration.Phase;
}
