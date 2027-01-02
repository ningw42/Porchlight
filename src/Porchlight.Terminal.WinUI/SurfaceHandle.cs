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

    internal ulong ResetEpoch => InputStamp.Epoch;

    // The epoch remains readable for lifetime comparisons after a fault.
    // Delivery must also inspect the fault bit before invoking a sink.
    internal (ulong Epoch, bool Faulted) InputStamp
    {
        get
        {
            var status = GetResetEpoch(this, out var epoch);
            if (status != Status.Faulted) Check(status);
            return (epoch, status == Status.Faulted);
        }
    }

    internal string ReadViewportRow(int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        Check(ReadText((byte* buffer, nuint cap, out nuint length) =>
        {
            var status = ReadRow(this, (uint)row, buffer, cap, out length);
            if (status == Status.InvalidArgument) throw new ArgumentOutOfRangeException(nameof(row));
            return status;
        }, out var text));
        return text;
    }

    internal string ReadSelectedText()
    {
        Check(ReadText((byte* buffer, nuint cap, out nuint length) =>
            ReadSelection(this, buffer, cap, out length), out var text));
        return text;
    }

    internal Status CopySelection(bool clear, out string text, out ChangedFlags changed)
    {
        ChangedFlags flags = 0;
        var status = ReadText((byte* buffer, nuint cap, out nuint length) =>
            NativeMethods.CopySelection(this, (byte)(clear ? 1 : 0), buffer, cap, out length, out flags), out text);
        changed = flags;
        return status;
    }

    internal void AllowProgramWrites(bool allow) => Check(SetInteraction(this, (byte)(allow ? 1 : 0)));

    internal Status TakeRequest(RequestKind kind, out RequestDisposition disposition, out string text)
    {
        RequestDisposition value = default;
        var status = ReadText((byte* buffer, nuint cap, out nuint length) =>
            NativeMethods.TakeRequest(this, kind, buffer, cap, out length, out value), out text);
        disposition = value;
        return status;
    }

    private delegate Status TextReader(byte* buffer, nuint capacity, out nuint length);

    private static Status ReadText(TextReader read, out string text)
    {
        // A worker can change the row or selection between sizing and copying.
        // Let the caller publish a native fault after leaving the controller gate.
        text = "";
        byte[] bytes = [];
        try
        {
            while (true)
            {
                fixed (byte* buffer = bytes)
                {
                    var status = read(buffer, (nuint)bytes.Length, out var length);
                    if (status != Status.BufferTooSmall)
                    {
                        if (status == Status.Ok) text = Encoding.UTF8.GetString(bytes, 0, checked((int)length));
                        return status;
                    }
                    // Clear and empty text also need a non-null destination to commit the take.
                    bytes = new byte[Math.Max(1, checked((int)length))];
                }
            }
        }
        catch (Exception error) when (error is OverflowException or OutOfMemoryException)
        {
            return Status.OutOfMemory;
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

    // Input commits under the controller gate; publish any fault after unlocking.
    internal bool TryScrollToBottom(out ChangedFlags changed)
    {
        var status = NativeMethods.ScrollTo(this, ulong.MaxValue, out changed);
        if (status == Status.Faulted) return false;
        Check(status);
        return true;
    }

    internal ChangedFlags ScrollBy(long delta)
    {
        Check(NativeMethods.ScrollBy(this, delta, out var changed));
        return changed;
    }

    // Even a failed interaction can publish changes. Return the status and
    // packet together so the controller can reconcile them outside its gate.
    internal Status Pointer(in PointerEvent input, out PointerResult result)
    {
        var status = NativeMethods.Pointer(this, in input, out result);
        if (status != Status.Ok) return status;
        if (result.ByteCount > PointerPacketBytes || result.Copies > PointerMaxCopies ||
            (result.ByteCount == 0) != (result.Copies == 0))
            throw new InvalidOperationException("Invalid terminal pointer packet.");
        return Status.Ok;
    }

    // The packet is caller-owned. Expand a burst only after the delivery commit,
    // outside the controller gate, so it occupies a single transport record.
    internal static void DeliverPointerReport(ITerminalByteSink target, PointerResult result)
    {
        var packet = new ReadOnlySpan<byte>(result.Bytes, result.ByteCount);
        if (result.Copies == 1)
        {
            target.SendUserInput(packet, TerminalUserInputKind.Pointer);
            return;
        }
        var burst = new byte[packet.Length * result.Copies];
        for (int i = 0; i < burst.Length; i += packet.Length)
            packet.CopyTo(burst.AsSpan(i));
        target.SendUserInput(burst, TerminalUserInputKind.Pointer);
    }

    internal Status ApplyComposition(ulong epoch, NormalizedEdit edit, out byte[] bytes, out CompositionResult result)
    {
        var next = edit.Next;
        fixed (char* commit = edit.Committed, text = next?.Text)
        fixed (PreeditClause* clauses = next?.Clauses)
        {
            Preedit preview = next is null ? default : next.ToNative(text, clauses);
            CompositionEdit input = new()
            {
                ResetEpoch = epoch, Commit = commit, CommitLength = (uint)(edit.Committed?.Length ?? 0),
                Next = next is null ? null : &preview
            };
            bytes = [];
            var status = NativeMethods.ApplyComposition(this, input, null, 0, out result);
            if (status != Status.BufferTooSmall) return status;
            bytes = new byte[checked((int)result.Written)];
            fixed (byte* buffer = bytes)
                return NativeMethods.ApplyComposition(this, input, buffer, (nuint)bytes.Length, out result);
        }
    }

    internal static TextExtent? MeasureComposition(in TextBasis basis, ulong epoch, ulong revision,
        PreeditSnapshot? next, int start, int end)
    {
        fixed (char* text = next?.Text)
        fixed (PreeditClause* clauses = next?.Clauses)
        {
            Preedit preview = next is null ? default : next.ToNative(text, clauses);
            return MeasureText(basis, epoch, revision, next is null ? null : &preview,
                (uint)start, (uint)end, out var extent) == Status.Ok ? extent : null;
        }
    }

    internal ChangedFlags ClearSelection()
    {
        Check(NativeMethods.ClearSelection(this, out var changed));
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
                CustomSelection = 1, Selection = value.Selection,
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

    internal bool TrySetFocused(bool focused, bool allowReport, out FocusResult result)
    {
        var status = NativeMethods.SetFocused(this, (byte)(focused ? 1 : 0), (byte)(allowReport ? 1 : 0), out result);
        if (status == Status.Faulted) return false; // Publish after releasing the controller gate.
        Check(status);
        return true;
    }

    internal ChangedFlags Reset()
    {
        Check(ResetSurface(this, out var changed));
        return changed;
    }

    internal byte[] EncodeKey(KeyEvent key, ReadOnlySpan<byte> text, bool allowWin32, out KeyOutcome outcome)
    {
        fixed (byte* data = text)
        {
            key.Text = data;
            key.TextLength = (nuint)text.Length;
            if (allowWin32) key.Flags |= KeyFlags.AllowWin32Input;
            else key.Flags &= ~KeyFlags.AllowWin32Input;
            byte[] bytes = [];
            while (true)
            {
                fixed (byte* buffer = bytes)
                {
                    var status = NativeMethods.EncodeKey(this, &key, buffer, (nuint)bytes.Length, out var result);
                    if (ResizeAndRetryEncoding(status, result.Written, ref bytes)) continue;
                    outcome = result.Outcome;
                    return bytes;
                }
            }
        }
    }

    internal Status EncodePaste(ReadOnlySpan<byte> text, bool confirmed, out byte[] bytes)
    {
        bytes = [];
        fixed (byte* data = text)
        {
            while (true)
            {
                fixed (byte* buffer = bytes)
                {
                    var status = NativeMethods.EncodePaste(this, data, (nuint)text.Length, (byte)(confirmed ? 1 : 0),
                        buffer, (nuint)bytes.Length, out var written);
                    if (status is Status.Rejected or Status.Faulted)
                    {
                        bytes = [];
                        return status;
                    }
                    if (!ResizeAndRetryEncoding(status, written, ref bytes)) return status;
                }
            }
        }
    }

    // VT can change modes between native calls. Grow on demand and submit only the final bytes.
    private bool ResizeAndRetryEncoding(Status status, nuint written, ref byte[] bytes)
    {
        if (status == Status.BufferTooSmall)
        {
            bytes = new byte[checked((int)written)];
            return true;
        }
        Check(status);
        if (written != (nuint)bytes.Length) Array.Resize(ref bytes, checked((int)written));
        return false;
    }

    private void Check(Status status)
    {
        // The native call has returned. Retire every path that saw PT_FAULTED,
        // including direct writes and view-owned grid changes, before throwing.
        if (status == Status.Faulted) onFault();
        if (status != Status.Ok) throw Error(status);
    }

    internal static InvalidOperationException Error(Status status)
        => new(Marshal.PtrToStringUTF8(ResultString(status)));
}
