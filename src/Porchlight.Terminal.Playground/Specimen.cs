using System.Text;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal sealed class Specimen(ITerminalViewBinding binding, TerminalInputMode inputMode) : ITerminalByteSink
{
    // The literal end marker needs consent even on the initial bracketed specimen.
    internal const string UnsafePaste = "a\x1b[201~b";

    internal static ReadOnlySpan<byte> ExampleSite => "\x1b]8;;https://example.org/\aExample site\x1b]8;;\a"u8;
    internal static readonly byte[] Links = [.. ExampleSite, .. "  Ctrl+click to open\r\n"u8,
        .. "\x1b]8;;file:///C:/sample.txt\aLocal file\x1b]8;;\a    Blocked in the Playground\r\n"u8,
        .. "Plain text: example.org"u8];

    private bool osc52;
    private ImeSpecimen? ime;
    internal string? ImeStatus => ime?.Status;

    internal void StartIme(ImeSpecimen sample)
    {
        ime = sample;
        Binding.Write(sample.Prompt);
    }

    internal Task SplitRisAsync() => Task.Run(() =>
    {
        Binding.Write("\x1b"u8);
        Binding.Write("c"u8);
    });

    internal void StartOsc52()
    {
        osc52 = true;
        Binding.Write("OSC 52: press w to write the clipboard or c to clear it.\r\n"u8);
    }

    public TerminalInputMode InputMode => inputMode;
    public ITerminalViewBinding Binding => binding;
    public StringBuilder Replies { get; } = new();
    public event Action? TrafficChanged;
    public int ReplyBytes => Replies.Length; // Replies are ASCII.
    public int KeyboardBytes { get; private set; }
    public int PasteBytes { get; private set; }
    public int PointerBytes { get; private set; }
    public string LastPointerReport { get; private set; } = "—";
    public int FocusBytes { get; private set; }
    public void OnFocusChanged(bool focused, ReadOnlySpan<byte> report)
    {
        if (report.IsEmpty) return;
        FocusBytes += report.Length;
        TrafficChanged?.Invoke();
    }
    public void SendProtocolReply(ReadOnlySpan<byte> bytes) => Replies.Append(Encoding.ASCII.GetString(bytes));
    public void SendUserInput(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind)
    {
        ime?.Receive(bytes, kind);
        switch (kind)
        {
            case TerminalUserInputKind.Keyboard:
                KeyboardBytes += bytes.Length;
                if (osc52 && bytes.SequenceEqual("w"u8)) Binding.Write("\x1b]52;c;UG9yY2hsaWdodCBPU0MgNTI=\a"u8);
                if (osc52 && bytes.SequenceEqual("c"u8)) Binding.Write("\x1b]52;;\x1b\\"u8);
                break;
            case TerminalUserInputKind.Paste: PasteBytes += bytes.Length; break;
            case TerminalUserInputKind.Pointer:
                PointerBytes += bytes.Length;
                // A wheel burst can contain hundreds of copies. Show only the final report.
                int escape = bytes.LastIndexOf((byte)27);
                if (escape >= 0) LastPointerReport = "ESC" + Encoding.ASCII.GetString(bytes[(escape + 1)..]);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
        TrafficChanged?.Invoke();
    }

    internal static TerminalAppearance Appearance(bool light) => new()
    {
        Foreground = light ? new(20, 30, 40) : new(230, 240, 250),
        Background = light ? new(245, 248, 250) : new(12, 12, 12),
        Cursor = light ? new(0, 0, 0) : new(255, 255, 255),
        Palette = [new(), new(205, 49, 49), new(13, 188, 121), new(229, 229, 16),
            light ? new(166, 210, 248) : new(26, 68, 112), new(188, 63, 188), new(17, 168, 205), new(229, 229, 229),
            new(102, 102, 102), new(241, 76, 76), new(35, 209, 139), new(245, 245, 67),
            new(59, 142, 234), new(214, 112, 214), new(41, 184, 219), new(255, 255, 255)]
    };

    // Let Ghostty advance to each | at column 6. Green on black isolates foreground
    // ink from the emoji palette even when ClearType is enabled.
    internal static ReadOnlySpan<byte> Unicode =>
        "\x1b[?2027h ABC  |  e  ASCII\r\n"u8 +
        " 界ｱ  |  e\u0301  漢字 あ ア 한 Ａ\r\n"u8 +
        " \x1b[38;2;0;255;0;48;2;0;0;0m❤\ufe0e\x1b[0m \x1b[38;2;0;255;0;48;2;0;0;0m❤\ufe0f\x1b[0m |  😀 🚀 👩‍💻 👍🏽 1️⃣ 🇺🇸\r\n"u8 +
        " 界   |  कि क्‍ष  بَبب  שָ  กิ้\r\n"u8 +
        " \x1b[48;2;255;255;255;38;2;12;12;12m界\x1b[0m   |  \x1b[4;58;2;255;128;0me\u0301\u0302\u0308 漢字\x1b[0m"u8 +
        "\x1b[2 q\x1b[4;3H"u8; // Steady block on the wide tail, above an explicit contrast control.

    internal static byte[] Selection(int columns)
    {
        // Split one word at the measured margin without inserting a hard break.
        var text = new StringBuilder("\x1b[?2027h");
        int labelWidth = columns - " soft".Length;
        if (labelWidth >= 0) text.Append("start ".PadRight(labelWidth, '-'), 0, labelWidth).Append(' ');
        text.Append("softwrap end\r\n");
        for (int i = 1; i <= 500; i++)
            text.Append($"{i:D4}  alpha  bravo  界  e\u0301  😀\r\n");
        return Encoding.UTF8.GetBytes(text.Append("END").ToString());
    }

    internal static string History(int columns, int count)
    {
        var text = new StringBuilder();
        string tail = new('-', columns + 12);
        for (int i = 1; i <= count; i++) text.Append($"{i:D4} wrapped {tail}\r\n");
        return text.ToString();
    }

    internal static (byte[] Bytes, int Ready, byte[] Live) Snapshot(TerminalGridSize grid, bool cold)
    {
        var vt = new StringBuilder("\x1b[6n\x1b[48;2;129;40;133m");
        var history = History(grid.Columns, 2100);
        vt.Append(history.AsSpan(0, 4)).Append("\x1b[48;2;135;50;27m").Append(history.AsSpan(4));
        if (cold) vt.Append("\x1b[?1049h\x1b[?2026h\x1b[H\x1b[48;2;18;162;92m    ALT");
        else vt.Append("\x1b[H\x1b[0m\x1b[2KREADY ");
        // End the snapshot partway through a real CSI. Only live bytes complete it and ask for a reply.
        vt.Append("\x1b[48;2;45;");
        var (bytes, ready) = TerminalSnapshot.FromVt(grid, 10_000, Encoding.UTF8.GetBytes(vt.ToString()));
        return (bytes, ready, "110;230m A\x1b[48;2;252;192;42m B\x1b[0m\x1b[6n"u8.ToArray());
    }
}
