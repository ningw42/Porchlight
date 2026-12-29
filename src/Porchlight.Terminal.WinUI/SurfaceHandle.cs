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
    internal delegate Status MeasureAppearance(SurfaceHandle surface, in Appearance appearance, out LayoutResult result);

    private readonly MeasureAppearance measureAppearance;
    private readonly MeasureViewport measureViewport;
    private readonly Action onFault;

    internal SurfaceHandle(Action onFault, MeasureViewport measureViewport, MeasureAppearance measureAppearance) : base(true)
    {
        this.onFault = onFault;
        this.measureViewport = measureViewport;
        this.measureAppearance = measureAppearance;
        Check(Create(null, out var value));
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
            return s.ToState();
        }
    }

    internal string ReadViewportRow(int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        // A worker can publish a longer row between sizing and copying.
        byte[] bytes = [];
        while (true)
        {
            fixed (byte* buffer = bytes)
            {
                var status = ReadRow(this, (uint)row, buffer, (nuint)bytes.Length, out var length);
                if (status == Status.InvalidArgument) throw new ArgumentOutOfRangeException(nameof(row));
                if (status == Status.Ok) return Encoding.UTF8.GetString(bytes, 0, checked((int)length));
                bytes = AllocateOutput(status, length);
            }
        }
    }

    internal ChangedFlags Begin(TerminalStreamKind kind)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        Check(NativeMethods.Begin(this, kind, out var changed));
        return changed;
    }

    internal ChangedFlags CommitInitialVt()
    {
        Check(NativeMethods.CommitInitialVt(this, out var changed));
        return changed;
    }

    internal ChangedFlags End(EndReason reason)
    {
        var status = NativeMethods.End(this, reason, out var changed);
        if (reason == EndReason.Cancel && status == Status.Faulted) return 0;
        Check(status);
        return changed;
    }

    internal WriteResult Write(ReadOnlySpan<byte> bytes, Span<byte> replies, out ChangedFlags changed)
    {
        WriteResult result = default;
        fixed (byte* data = bytes, buffer = replies)
            Check(NativeMethods.Write(this, data, (nuint)bytes.Length, buffer, (nuint)replies.Length,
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

    internal ChangedFlags ScrollTo(ulong firstRow)
    {
        Check(NativeMethods.ScrollTo(this, firstRow, out var changed));
        return changed;
    }

    internal bool TrySetAppearance(TerminalAppearance value, out LayoutResult result)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(value.Font);
        var colors = value.Palette.AsSpan();
        if (colors.Length is not (0 or 16 or 256)) throw new ArgumentOutOfRangeException(nameof(value.Palette));
        var family = Encoding.UTF8.GetBytes(value.Font.Family ?? "");
        fixed (byte* name = family)
        fixed (TerminalRgb* palette = colors)
        {
            Appearance appearance = new()
            {
                FontFamilyUtf8 = name, FontFamilyLength = (nuint)family.Length,
                FontSizeDip = value.Font.SizeDip, FontWeight = value.Font.Weight,
                Palette = palette, PaletteCount = (ushort)colors.Length, CustomColors = 1,
                Foreground = value.Foreground, Background = value.Background, Cursor = value.Cursor,
                DefaultCursorStyle = value.DefaultCursorStyle, ScrollbackRows = value.ScrollbackRows,
                DisableScrollback = (byte)(value.DisableScrollback ? 1 : 0)
            };
            var status = measureAppearance(this, in appearance, out result);
            return CheckLayout(status, nameof(value));
        }
    }

    internal bool TrySetViewport(Viewport viewport, out LayoutResult result)
    {
        var status = measureViewport(this, in viewport, out result);
        return CheckLayout(status, nameof(viewport));
    }

    private bool CheckLayout(Status status, string parameter)
    {
        if (status == Status.RenderFailed) return false;
        if (status == Status.InvalidArgument) throw new ArgumentOutOfRangeException(parameter);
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
            var encoded = Encode(&key, data, key.TextLength);
            // Ghostty 1.1.0 substitutes a literal period for a committed keypad
            // decimal in legacy VT. Match that result, not a racy mode snapshot;
            // Win32 and Kitty records must retain the physical key.
            if (key.Code == PhysicalKey.NumpadDecimal && encoded is [(byte)'.']
                && !text.IsEmpty && !text.SequenceEqual("."u8)) return text.ToArray();
            return encoded;
        }
    }

    internal byte[] EncodePaste(ReadOnlySpan<byte> text)
    {
        fixed (byte* data = text) return Encode(null, data, (nuint)text.Length);
    }

    private byte[] Encode(KeyEvent* key, byte* text, nuint length)
    {
        // VT writes can change the keyboard or paste mode between native calls.
        // Grow on demand and send exactly the bytes produced by one successful call.
        byte[] bytes = [];
        while (true)
        {
            fixed (byte* buffer = bytes)
            {
                var capacity = (nuint)bytes.Length;
                var status = key == null
                    ? NativeMethods.EncodePaste(this, text, length, buffer, capacity, out var written)
                    : NativeMethods.EncodeKey(this, key, buffer, capacity, out written);
                if (status == Status.Ok) return written == capacity ? bytes : bytes[..checked((int)written)];
                bytes = AllocateOutput(status, written);
            }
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
