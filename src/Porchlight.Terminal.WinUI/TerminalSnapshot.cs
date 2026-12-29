using System.Runtime.InteropServices;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

public static class TerminalSnapshot
{
    /// <summary>Encode a synthetic checkpoint. ReadyLength is the exact inspectable prefix, not a reveal signal.</summary>
    public static unsafe (byte[] Bytes, int ReadyLength) FromVt(TerminalGridSize grid, uint scrollbackRows, ReadOnlySpan<byte> vt)
    {
        if (grid == default) throw new ArgumentOutOfRangeException(nameof(grid));
        // This is an explicit row budget. ABI v3 needs a separate flag for zero.
        Appearance appearance = new()
        {
            ScrollbackRows = scrollbackRows,
            DisableScrollback = (byte)(scrollbackRows == 0 ? 1 : 0)
        };
        Config config = new() { Rows = (uint)grid.Rows, Columns = (uint)grid.Columns, Appearance = &appearance };
        fixed (byte* input = vt)
        {
            var status = SnapshotFromVt(&config, input, (nuint)vt.Length, null, 0, out var info);
            if (status != Status.BufferTooSmall) throw new InvalidOperationException(Marshal.PtrToStringUTF8(ResultString(status)));
            var bytes = new byte[checked((int)info.TotalLength)];
            fixed (byte* output = bytes)
                status = SnapshotFromVt(&config, input, (nuint)vt.Length, output, (nuint)bytes.Length, out info);
            if (status != Status.Ok) throw new InvalidOperationException(Marshal.PtrToStringUTF8(ResultString(status)));
            return (bytes, checked((int)info.ReadyLength));
        }
    }
}
