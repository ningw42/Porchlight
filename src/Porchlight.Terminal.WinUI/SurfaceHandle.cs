using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]

namespace Porchlight.Terminal.WinUI;

internal sealed unsafe partial class SurfaceHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Library = "Porchlight.Terminal.dll";
    private enum Status { Ok, InvalidArgument, OutOfMemory, BufferTooSmall, Faulted, Internal }

    [StructLayout(LayoutKind.Sequential)]
    private struct Snapshot
    {
        public ushort Columns, Rows, CursorColumn, CursorRow;
        public byte Visible, PendingWrap;
        public TerminalActiveScreen Screen;
        public byte RenderHold;
        public uint KittyFlags;
        public TerminalInputModes Modes;
        public uint CellWidth, CellHeight;
        public ulong TotalRows, ScrollOffset, Revision;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WriteResult
    {
        public nuint Length, Remaining;
    }

    static SurfaceHandle()
    {
        if (AbiVersion() != 1)
            throw new BadImageFormatException("Incompatible Porchlight.Terminal ABI.");
    }

    private readonly Action onFault;

    internal SurfaceHandle(Action onFault) : base(true)
    {
        this.onFault = onFault;
        Check(Create(0, out var value));
        SetHandle(value);
    }

    protected override bool ReleaseHandle()
    {
        Destroy(ref handle);
        return true;
    }

    internal TerminalState State
    {
        get
        {
            Check(GetState(this, out var s));
            return new(new(s.Rows, s.Columns), new(s.CursorColumn, s.CursorRow, s.Visible != 0, s.PendingWrap != 0),
                s.Screen, s.RenderHold != 0, s.KittyFlags, s.Modes, s.TotalRows, s.ScrollOffset,
                new(s.CellWidth, s.CellHeight), s.Revision);
        }
    }

    internal string ReadViewportRow(int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        var status = ReadRow(this, (uint)row, null, 0, out var length);
        if (status == Status.InvalidArgument) throw new ArgumentOutOfRangeException(nameof(row));
        var bytes = AllocateOutput(status, length);
        if (bytes.Length == 0) return "";
        fixed (byte* buffer = bytes)
            Check(ReadRow(this, (uint)row, buffer, length, out length));
        return Encoding.UTF8.GetString(bytes, 0, checked((int)length));
    }

    internal WriteResult Write(ReadOnlySpan<byte> bytes, Span<byte> replies, out int changed)
    {
        WriteResult result = default;
        fixed (byte* data = bytes, buffer = replies)
            Check(WriteVt(this, data, (nuint)bytes.Length, buffer, (nuint)replies.Length,
                replies.IsEmpty ? null : &result, out changed));
        return result;
    }

    internal WriteResult Drain(Span<byte> replies)
    {
        fixed (byte* buffer = replies)
        {
            Check(DrainReplies(this, buffer, (nuint)replies.Length, out var result));
            return result;
        }
    }

    internal int Resize(TerminalGridSize grid)
    {
        Check(ResizeSurface(this, (uint)grid.Columns, (uint)grid.Rows, 0, 0, out var changed));
        return changed;
    }

    internal int Reset()
    {
        Check(ResetSurface(this, out var changed));
        return changed;
    }

    internal byte[] EncodeKey(KeyEvent key, ReadOnlySpan<byte> text, bool allowWin32)
    {
        fixed (byte* data = text)
        {
            key.Text = data;
            key.TextLength = (nuint)text.Length;
            key.AllowWin32Input = (byte)(allowWin32 ? 1 : 0);
            var status = EncodeKey(this, &key, null, 0, out var length);
            var bytes = AllocateOutput(status, length);
            if (bytes.Length == 0) return bytes;
            fixed (byte* buffer = bytes)
                Check(EncodeKey(this, &key, buffer, length, out _));
            return bytes;
        }
    }

    internal byte[] EncodePaste(ReadOnlySpan<byte> text)
    {
        fixed (byte* data = text)
        {
            var status = EncodePaste(this, data, (nuint)text.Length, null, 0, out var length);
            var bytes = AllocateOutput(status, length);
            if (bytes.Length == 0) return bytes;
            fixed (byte* buffer = bytes)
                Check(EncodePaste(this, data, (nuint)text.Length, buffer, length, out _));
            return bytes;
        }
    }

    private byte[] AllocateOutput(Status status, nuint length)
    {
        if (status != Status.BufferTooSmall) Check(status);
        return length == 0 ? [] : new byte[checked((int)length)];
    }

    private void Check(Status status)
    {
        // The native call has returned. Retire every path that saw PT_FAULTED,
        // including direct writes and view-owned grid changes, before throwing.
        if (status == Status.Faulted) onFault();
        if (status != Status.Ok) throw new InvalidOperationException(Marshal.PtrToStringUTF8(ResultString(status)));
    }

    [LibraryImport(Library, EntryPoint = "pt_abi_version")]
    private static partial uint AbiVersion();
    [LibraryImport(Library, EntryPoint = "pt_result_string")]
    private static partial nint ResultString(Status status);
    [LibraryImport(Library, EntryPoint = "pt_surface_create")]
    private static partial Status Create(nint config, out nint surface);
    [LibraryImport(Library, EntryPoint = "pt_surface_destroy")]
    private static partial void Destroy(ref nint surface);

    // The generated SafeHandle marshaller brackets every call with
    // DangerousAddRef/DangerousRelease, including exceptions and sizing calls.
    [LibraryImport(Library, EntryPoint = "pt_surface_get_state")]
    private static partial Status GetState(SurfaceHandle surface, out Snapshot state);
    [LibraryImport(Library, EntryPoint = "pt_surface_read_row_utf8")]
    private static partial Status ReadRow(SurfaceHandle surface, uint row, byte* buffer, nuint cap, out nuint length);
    [LibraryImport(Library, EntryPoint = "pt_surface_write")]
    private static partial Status WriteVt(SurfaceHandle surface, byte* data, nuint len, byte* buffer, nuint cap, WriteResult* result, out int changed);
    [LibraryImport(Library, EntryPoint = "pt_surface_drain_replies")]
    private static partial Status DrainReplies(SurfaceHandle surface, byte* buffer, nuint cap, out WriteResult result);
    [LibraryImport(Library, EntryPoint = "pt_surface_resize")]
    private static partial Status ResizeSurface(SurfaceHandle surface, uint columns, uint rows, uint width, uint height, out int changed);
    [LibraryImport(Library, EntryPoint = "pt_surface_encode_key")]
    private static partial Status EncodeKey(SurfaceHandle surface, KeyEvent* key, byte* buffer, nuint cap, out nuint length);
    [LibraryImport(Library, EntryPoint = "pt_surface_encode_paste")]
    private static partial Status EncodePaste(SurfaceHandle surface, byte* text, nuint len, byte* buffer, nuint cap, out nuint length);
    [LibraryImport(Library, EntryPoint = "pt_surface_reset")]
    private static partial Status ResetSurface(SurfaceHandle surface, out int changed);
}
