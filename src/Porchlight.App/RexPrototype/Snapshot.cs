using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using Porchlight.Multiplexer;

namespace Porchlight.App;

// libghostty-vt 1.1.0 x64, include/ghostty/vt/{io,snapshot,terminal,formatter}.h.
// Run on a worker: GhosttyReader is synchronous; once FINISH is decoded, give
// the exact unused tail of the last websocket message to the live VT filter.
sealed class Snapshot(ClientWebSocket socket, CancellationToken ct, Action<string> log)
{
    const string Lib = "ghostty-vt.dll";
    delegate byte Read(nint context, nint target, nuint capacity, out nuint count);
    [StructLayout(LayoutKind.Sequential)]
    struct Reader { public nint Read, Context; }
    [DllImport(Lib)] static extern int ghostty_snapshot_decoder_new(nint allocator, out nint d, Reader reader);
    [DllImport(Lib)] static extern int ghostty_snapshot_decoder_ready(nint d, out nint term);
    [DllImport(Lib)] static extern int ghostty_snapshot_decoder_get(nint d, int key, out ulong val);
    [DllImport(Lib)] static extern int ghostty_snapshot_decoder_next(nint d);
    [DllImport(Lib)] static extern void ghostty_snapshot_decoder_free(nint d);
    [DllImport(Lib)] static extern void ghostty_terminal_free(nint term);
    [DllImport(Lib)] static extern int ghostty_terminal_get(nint term, int key, ref uint val);
    [DllImport(Lib)] static extern void ghostty_terminal_vt_write(nint term, byte[] data, nuint len);
    [DllImport(Lib)] static extern int ghostty_terminal_resize(nint term, ushort cols, ushort rows, uint w, uint h);
    [DllImport(Lib)] static extern int ghostty_formatter_terminal_new(nint allocator, out nint f, nint term);
    [DllImport(Lib)] static extern int ghostty_formatter_set(nint f, int opt, ref uint value);
    [DllImport(Lib)] static extern int ghostty_formatter_format_buf(nint f, [Out] byte[] output, nuint cap, out nuint len);
    [DllImport(Lib)] static extern void ghostty_formatter_free(nint f);
    [DllImport(Lib)] static extern int ghostty_render_state_new(nint allocator, out nint state);
    [DllImport(Lib)] static extern int ghostty_render_state_update(nint state, nint term);
    [DllImport(Lib)] static extern int ghostty_render_state_get(nint state, int key, ref uint value);
    [DllImport(Lib)] static extern void ghostty_render_state_free(nint state);
    static void Check(int r, [System.Runtime.CompilerServices.CallerArgumentExpression("r")] string? op = null)
    {
        if (r != 0) throw new Exception($"{op}: {r}");
    }

    byte[] message = [];
    int pos, consumed, messages;
    Exception? error;
    public byte[] Tail => message[pos..];
    byte Pull(nint _, nint dest, nuint cap, out nuint count)
    {
        count = 0;
        try
        {
            while (pos == message.Length)
            {
                message = Wire.Message(socket, ct).GetAwaiter().GetResult();
                messages++;
                pos = 0;
            }
            var n = Math.Min((int)cap, message.Length - pos);
            Marshal.Copy(message, pos, dest, n);
            pos += n;
            consumed += n;
            count = (nuint)n;
            return 1;
        }
        catch (Exception ex) { error = ex; return 0; }
    }

    public (byte[] Primary, byte[] Alternate) Decode(bool both, bool slow, TerminalSize? reflow, bool patchCursor)
    {
        Read read = Pull;
        nint d = 0, term = 0;
        try
        {
            Check(ghostty_snapshot_decoder_new(0, out d, new Reader { Read = Marshal.GetFunctionPointerForDelegate(read) }));
            Check(ghostty_snapshot_decoder_ready(d, out term));
            uint Get(int key) { uint v = 0; Check(ghostty_terminal_get(term, key, ref v)); return v; }
            Check(ghostty_snapshot_decoder_get(d, 2, out var ready));
            Check(ghostty_snapshot_decoder_get(d, 3, out var history));
            bool alt = Get(6) == 1;
            log($"READY {ready} bytes {Get(1)}x{Get(2)} history={history} alt={alt} cursor0={Get(3)},{Get(4)} shown={Get(7)}");
            if (slow) Thread.Sleep(280); // starve the reader, NOT a reveal timer
            int code;
            while ((code = ghostty_snapshot_decoder_next(d)) == 0) { }
            if (code != -4) Check(code); // GHOSTTY_NO_VALUE
            Check(ghostty_snapshot_decoder_get(d, 2, out var finish));
            if (finish != (ulong)consumed) throw new InvalidDataException("decoder read ahead");
            log($"FINISH {finish} bytes in {messages} WS messages; live suffix={message.Length - pos}");
            ghostty_snapshot_decoder_free(d);
            d = 0;
            if (reflow is { } s) Check(ghostty_terminal_resize(term, (ushort)s.Columns, (ushort)s.Rows, 9, 18));
            var active = Format(term);
            Check(ghostty_render_state_new(0, out var state));
            try
            {
                Check(ghostty_render_state_update(state, term));
                uint Field(int key) { uint v = 0; Check(ghostty_render_state_get(state, key, ref v)); return v; }
                var style = Field(10);
                var blinking = Field(12) != 0;
                log($"Ghostty cursor style={style} blinking={blinking} DECSCUSR patch={patchCursor} sync={Encoding.UTF8.GetString(active).Contains("\x1b[?2026h")}");
                if (patchCursor)
                {
                    int shape = style switch { 0 => 6, 1 => 2, 2 => 4, _ => throw new InvalidDataException() };
                    active = [.. active, .. Encoding.ASCII.GetBytes($"\x1b[{shape - (blinking ? 1 : 0)} q")];
                }
            }
            finally { ghostty_render_state_free(state); }
            if (!alt) return (active, []);
            if (!both) return ([], active);
            var leave = "\x1b[?1049l"u8.ToArray();
            ghostty_terminal_vt_write(term, leave, (nuint)leave.Length);
            if (Get(6) != 0) throw new Exception("no primary");
            log($"saved primary cursor0={Get(3)},{Get(4)}");
            return (Format(term), active);
        }
        catch when (error != null) { throw error; }
        finally
        {
            if (d != 0) ghostty_snapshot_decoder_free(d);
            if (term != 0) ghostty_terminal_free(term);
            GC.KeepAlive(read);
        }
    }

    static byte[] Format(nint term)
    {
        Check(ghostty_formatter_terminal_new(0, out var f, term));
        try
        {
            uint vt = 1, extras = 0xfff;
            Check(ghostty_formatter_set(f, 1, ref vt));
            Check(ghostty_formatter_set(f, 2, ref vt)); // unwrap soft breaks
            Check(ghostty_formatter_set(f, 5, ref extras));
            var output = new byte[4 * 1024 * 1024];
            Check(ghostty_formatter_format_buf(f, output, (nuint)output.Length, out var len));
            return output[..(int)len];
        }
        finally { ghostty_formatter_free(f); }
    }
}
