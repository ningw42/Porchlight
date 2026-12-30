using System.Text;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

internal sealed class Specimen(ITerminalViewBinding binding, TerminalInputMode inputMode) : ITerminalByteSink
{
    public TerminalInputMode InputMode => inputMode;
    public ITerminalViewBinding Binding => binding;
    public StringBuilder Replies { get; } = new();
    public event Action? TrafficChanged;
    public int ReplyBytes => Replies.Length; // Replies are ASCII.
    public int KeyboardBytes { get; private set; }
    public int PasteBytes { get; private set; }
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
        if (kind == TerminalUserInputKind.Keyboard) KeyboardBytes += bytes.Length;
        else PasteBytes += bytes.Length;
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
