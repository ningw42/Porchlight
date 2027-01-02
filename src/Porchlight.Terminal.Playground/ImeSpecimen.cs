using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

// A fixed receiver script per view. Retain only counters and a sticky mismatch,
// never a copy of the user's input (including on unexpected deliveries).
internal sealed class ImeSpecimen(string label, byte[] prompt, byte[] expectedText, bool expectArrow = false)
{
    internal static ImeSpecimen Japanese() => new("A", "A: 日本 twice\r\n"u8.ToArray(), "日本日本"u8.ToArray());
    internal static ImeSpecimen Korean() => new("B", "B: 하난 + Right\r\n"u8.ToArray(), "하난"u8.ToArray(), expectArrow: true);
    private static ReadOnlySpan<byte> Arrow => "\x1b[C"u8;

    private int matched, sends;
    private bool arrow, early, mismatch;

    internal ReadOnlySpan<byte> Prompt => prompt;
    internal string Status
    {
        get
        {
            if (mismatch) return $"{label} · mismatch · sends {sends}";
            int actual = matched + (arrow ? Arrow.Length : 0);
            int total = expectedText.Length + (expectArrow ? Arrow.Length : 0);
            return $"{label} · {actual}/{total} bytes · sends {sends}" + (early ? " · early arrow" : "");
        }
    }

    internal void Receive(ReadOnlySpan<byte> bytes, TerminalUserInputKind kind)
    {
        sends++;
        if (kind != TerminalUserInputKind.Keyboard) mismatch = true;
        else if (expectArrow && !arrow && bytes.SequenceEqual(Arrow))
        {
            arrow = true;
            early = matched < expectedText.Length;
        }
        else if (!expectedText.AsSpan(matched).StartsWith(bytes)) mismatch = true;
        else matched += bytes.Length;
    }
}
