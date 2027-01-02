using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]

namespace Porchlight.Terminal.WinUI;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Viewport(uint WidthPx, uint HeightPx, float ScaleX, float ScaleY);

[Flags]
internal enum ChangedFlags : uint
{
    Frame = 1, Cursor = 2, GridSize = 4, Scrollbar = 8, Modes = 16,
    Events = 32, ClipboardWrite = 64, CellSize = 128, State = 256, Stream = 512, Selection = 1024, InputReset = 2048
}

internal static unsafe partial class NativeMethods
{
    private const string Library = "Porchlight.Terminal.dll";
    internal enum Status { Ok, InvalidArgument, OutOfMemory, BufferTooSmall, Faulted, Internal, DeviceLost, RenderFailed, InvalidState, Cancelled, Rejected }
    internal enum EndReason : uint { Eof, Cancel }

    internal enum TargetKind : uint { Composition, Offscreen }
    internal enum Driver : uint { Auto, Warp }
    internal enum FrameOutcome : uint { Unchanged, Drawn, Held, Waiting }
    internal const uint DrawForce = 1, DrawInspect = 2;
    internal const uint WheelPage = uint.MaxValue;
    internal const int PointerPacketBytes = 256, PointerMaxCopies = 512;
    internal enum PointerAction : uint { Begin = 1, Update, Hover, Wheel, Exit, AutoscrollTick, Sync, Cancel, DiscardFrame }
    [Flags]
    internal enum PointerButtons : byte { None = 0, Left = 1, Middle = 2, Right = 4, X1 = 8, X2 = 16 }
    [Flags]
    internal enum PointerFlags : byte
    {
        None = 0, CheckScrollOffset = 1, AllowReport = 2, Horizontal = 4,
        AllowCopy = 8, AllowPaste = 16, CopyOnSelection = 32, AllowLink = 64, LinkOnly = 128
    }
    [Flags]
    internal enum PointerEffects : uint
    {
        None = 0, Handled = 1, Capture = 2, Autoscroll = 4, Copy = 8, Paste = 16, LinkHover = 32, Link = 64
    }
    internal enum RequestKind : uint { PointerCopy = 1, ProgramWrite = 2, Link = 3 }
    internal enum RequestDisposition : uint { Absent, Clear, Text }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PointerEvent
    {
        public double XPx, YPx;
        public ulong TimeNs, RepeatIntervalNs, PresentedScrollOffset;
        public PointerAction Action;
        public uint MappingEpoch;
        public int WheelDelta;
        public uint WheelLines;
        public ushort RepeatWidthPx, RepeatHeightPx, Modifiers;
        public PointerFlags Flags;
        public PointerButtons Buttons;
        public ulong PresentedRevision;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PointerResult
    {
        public ChangedFlags Changed;
        public PointerEffects Effects;
        public uint MappingEpoch, AutoscrollIntervalMs;
        public ushort ByteCount, Copies;
        public fixed byte Bytes[PointerPacketBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Appearance
    {
        public byte* FontFamilyUtf8;
        public nuint FontFamilyLength;
        public TerminalRgb* Palette;
        public float FontSizeDip;
        public uint ScrollbackRows;
        public ushort FontWeight, PaletteCount;
        public TerminalCursorStyle DefaultCursorStyle;
        public byte DisableScrollback, CustomColors, Reserved0;
        public TerminalRgb Foreground;
        public byte Reserved1;
        public TerminalRgb Background;
        public byte Reserved2;
        public TerminalRgb Cursor;
        public byte CustomSelection;
        public TerminalRgb Selection;
        public byte Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Config
    {
        public uint Columns, Rows;
        public Appearance* Appearance;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LayoutResult
    {
        public ChangedFlags Changed;
        public int GraphicsHR;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyResult
    {
        public nuint Written;
        public KeyOutcome Outcome;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FocusResult
    {
        public ChangedFlags Changed;
        public fixed byte Report[3];
        public byte ReportLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SnapshotInfo
    {
        public nuint TotalLength, ReadyLength;
    }

    [Flags]
    internal enum TextFlags : uint
    {
        HasPosition = 1, CursorVisible = 2, GraphemeClustering = 4, PendingWrap = 8, PreeditActive = 16
    }

    internal enum ClauseStyle : uint { Input, Converted, TargetConverted, TargetUnconverted, Error, Fixed }
    internal enum ActiveEnd : byte { End, Start, None }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PreeditClause
    {
        public uint Start, End;
        public ClauseStyle Style;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Preedit
    {
        public char* Text;
        public PreeditClause* Clauses;
        public uint Length, ClauseCount, SelectionStart, SelectionEnd;
        public ActiveEnd ActiveEnd;
        public byte Interim;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CompositionEdit
    {
        public ulong ResetEpoch;
        public char* Commit;
        public Preedit* Next;
        public uint CommitLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CompositionResult
    {
        public nuint Written;
        public ulong PreeditRevision;
        public ChangedFlags Changed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TextBasis
    {
        public ulong ResetEpoch, Revision, PreeditRevision;
        public Viewport Viewport;
        public uint CellWidthPx, CellHeightPx, BarWidthPx;
        public ushort Columns, Rows, Column, Row;
        public TextFlags Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TextExtent
    {
        public int LeftPx, TopPx, RightPx, BottomPx;
        public uint Clipped;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        public Snapshot State;
        public Viewport Viewport;
        public nint BindSwapChain;
        public FrameOutcome Outcome;
        public int GraphicsHR;
        public TextBasis Text;
    }

    static NativeMethods()
    {
        if (AbiVersion() != 8)
            throw new BadImageFormatException("Incompatible Porchlight.Terminal ABI.");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Snapshot
    {
        public ushort Columns, Rows, CursorColumn, CursorRow;
        public byte Visible, PendingWrap;
        public TerminalActiveScreen Screen;
        public byte RenderHold, ViewportActive, Measured, FontFallback, HasSelection;
        public uint KittyFlags;
        public TerminalInputModes Modes;
        public uint CellWidth, CellHeight;
        public TerminalPhase Phase;
        public uint MappingEpoch;
        public ulong TotalRows, ScrollOffset, VisibleRows, Revision, SnapshotBytes, RestoredPrimaryRows;

        internal readonly TerminalState ToState() => new(new(Rows, Columns),
            new(CursorColumn, CursorRow, Visible != 0, PendingWrap != 0), Screen, RenderHold != 0,
            KittyFlags, Modes, new(TotalRows, VisibleRows, ScrollOffset, ViewportActive != 0),
            new(CellWidth, CellHeight), Revision, new(Phase, SnapshotBytes, RestoredPrimaryRows),
            Measured != 0, FontFallback != 0, HasSelection != 0) { MappingEpoch = MappingEpoch };
    }

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_abi_version")]
    internal static partial uint AbiVersion();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_result_string")]
    internal static partial nint ResultString(Status status);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_create")]
    internal static partial Status Create(Config* config, out nint surface);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_destroy")]
    internal static partial void Destroy(ref nint surface);

    // The generated SafeHandle marshaller brackets every call with
    // DangerousAddRef/DangerousRelease, including exceptions and sizing calls.
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_begin")]
    internal static partial Status Begin(SurfaceHandle surface, TerminalStreamKind kind, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_commit_initial_vt")]
    internal static partial Status CommitInitialVt(SurfaceHandle surface, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_end")]
    internal static partial Status End(SurfaceHandle surface, EndReason reason, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_get_state")]
    internal static partial Status GetState(SurfaceHandle surface, out Snapshot state);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_get_reset_epoch")]
    internal static partial Status GetResetEpoch(SurfaceHandle surface, out ulong epoch);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_read_row_utf8")]
    internal static partial Status ReadRow(SurfaceHandle surface, uint row, byte* buffer, nuint cap, out nuint length);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_write")]
    internal static partial Status Write(SurfaceHandle surface, byte* data, nuint len, byte* buffer, nuint cap, SurfaceHandle.WriteResult* result, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_drain_replies")]
    internal static partial Status DrainReplies(SurfaceHandle surface, byte* buffer, nuint cap, out SurfaceHandle.WriteResult result);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_snapshot_from_vt")]
    internal static partial Status SnapshotFromVt(Config* config, byte* vt, nuint length, byte* output, nuint cap, out SnapshotInfo info);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_scroll_to")]
    internal static partial Status ScrollTo(SurfaceHandle surface, ulong firstRow, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_scroll_by")]
    internal static partial Status ScrollBy(SurfaceHandle surface, long deltaRows, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_pointer")]
    internal static partial Status Pointer(SurfaceHandle surface, in PointerEvent input, out PointerResult result);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_set_interaction")]
    internal static partial Status SetInteraction(SurfaceHandle surface, byte allowOsc52Write);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_take_request")]
    internal static partial Status TakeRequest(SurfaceHandle surface, RequestKind kind, byte* buffer, nuint cap, out nuint length, out RequestDisposition disposition);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_read_selection_utf8")]
    internal static partial Status ReadSelection(SurfaceHandle surface, byte* buffer, nuint cap, out nuint length);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_copy_selection")]
    internal static partial Status CopySelection(SurfaceHandle surface, byte clear, byte* buffer, nuint cap, out nuint length, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_clear_selection")]
    internal static partial Status ClearSelection(SurfaceHandle surface, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_set_appearance")]
    internal static partial Status SetAppearance(SurfaceHandle surface, in Appearance appearance, out LayoutResult result);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_set_viewport")]
    internal static partial Status SetViewport(SurfaceHandle surface, in Viewport viewport, out LayoutResult result);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_encode_key")]
    internal static partial Status EncodeKey(SurfaceHandle surface, KeyEvent* key, byte* buffer, nuint cap, out KeyResult result);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_apply_composition")]
    internal static partial Status ApplyComposition(SurfaceHandle surface, in CompositionEdit edit,
        byte* buffer, nuint cap, out CompositionResult result);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_text_measure")]
    internal static partial Status MeasureText(in TextBasis basis, ulong resetEpoch, ulong preeditRevision,
        Preedit* preedit, uint start, uint end, out TextExtent extent);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_encode_paste")]
    internal static partial Status EncodePaste(SurfaceHandle surface, byte* text, nuint len, byte confirmed, byte* buffer, nuint cap, out nuint length);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_reset")]
    internal static partial Status ResetSurface(SurfaceHandle surface, out ChangedFlags changed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_surface_set_focused")]
    internal static partial Status SetFocused(SurfaceHandle surface, byte focused, byte allowReport, out FocusResult result);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_target_create")]
    internal static partial Status CreateTarget(TargetKind kind, Driver driver, out nint target);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_target_destroy")]
    internal static partial void DestroyTarget(ref nint target);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_target_draw")]
    internal static partial Status Draw(TargetHandle target, SurfaceHandle surface, uint flags, out Frame frame);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "pt_target_read_bgra")]
    internal static partial Status ReadBgra(TargetHandle target, byte* buffer, nuint capacity, uint stride, out nuint length);
}
