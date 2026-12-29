using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static Porchlight.Terminal.WinUI.NativeMethods;

namespace Porchlight.Terminal.WinUI;

internal sealed unsafe class SurfaceHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct WriteResult
    {
        public nuint Length, Remaining;
    }

    internal delegate Status MeasureViewport(SurfaceHandle surface, in Viewport viewport, out LayoutResult result);

    private readonly MeasureViewport measureViewport;
    private readonly Action onFault;

    internal SurfaceHandle(Action onFault, MeasureViewport measureViewport) : base(true)
    {
        this.onFault = onFault;
        this.measureViewport = measureViewport;
        Check(Create(null, out var value));
        SetHandle(value);
        Check(Begin(this, SourceKind.Empty, out _));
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
            return s.ToState();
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

    internal WriteResult Write(ReadOnlySpan<byte> bytes, Span<byte> replies, out ChangedFlags changed)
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

    internal bool TrySetViewport(Viewport viewport, out LayoutResult result)
    {
        var status = measureViewport(this, in viewport, out result);
        if (status == Status.RenderFailed) return false;
        if (status == Status.InvalidArgument) throw new ArgumentOutOfRangeException(nameof(viewport));
        Check(status);
        return true;
    }

    internal ChangedFlags SetFocused(bool focused)
    {
        Check(NativeMethods.SetFocused(this, (byte)(focused ? 1 : 0), out var changed));
        return changed;
    }

    internal ChangedFlags Reset()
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
            var status = NativeMethods.EncodeKey(this, &key, null, 0, out var length);
            var bytes = AllocateOutput(status, length);
            if (bytes.Length == 0) return bytes;
            fixed (byte* buffer = bytes)
                Check(NativeMethods.EncodeKey(this, &key, buffer, length, out _));
            return bytes;
        }
    }

    internal byte[] EncodePaste(ReadOnlySpan<byte> text)
    {
        fixed (byte* data = text)
        {
            var status = NativeMethods.EncodePaste(this, data, (nuint)text.Length, null, 0, out var length);
            var bytes = AllocateOutput(status, length);
            if (bytes.Length == 0) return bytes;
            fixed (byte* buffer = bytes)
                Check(NativeMethods.EncodePaste(this, data, (nuint)text.Length, buffer, length, out _));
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
}
