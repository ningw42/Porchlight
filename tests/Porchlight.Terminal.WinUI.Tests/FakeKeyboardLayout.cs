using Windows.System;

namespace Porchlight.Terminal.WinUI.Tests;

internal sealed class FakeKeyboardLayout : IKeyboardLayout
{
    internal const VirtualKey OemQuote = (VirtualKey)0xde;
    internal KeyboardState State { get; set; }
    private readonly Dictionary<VirtualKey, LayoutProbe> probes = [];

    internal FakeKeyboardLayout() => Set(OemQuote, "'", "'", "'", dead: true);

    internal void Set(VirtualKey key, string plain, string shiftOnly, string actual,
        string? noShift = null, string altGrNoShift = "", bool dead = false)
    {
        var text = new LayoutProbeText(actual, dead);
        probes[key] = new(0, false, default, new(plain), new(shiftOnly), new(noShift ?? plain),
            text, new(altGrNoShift), text.Win32Char);
    }

    public KeyboardState ReadModifiers() => State;

    public LayoutProbe Probe(VirtualKey key, byte scanCode, bool extended)
    {
        if (scanCode == 0 && key == VirtualKey.Up) (scanCode, extended) = (0x48, true);
        if (probes.TryGetValue(key, out var probe))
            return probe with { ScanCode = scanCode, Extended = extended, State = State };

        string plain = key switch
        {
            >= VirtualKey.A and <= VirtualKey.Z => char.ToLowerInvariant((char)key).ToString(),
            >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((char)key).ToString(),
            VirtualKey.Space => " ", VirtualKey.Enter => "\r", VirtualKey.Tab => "\t",
            _ => ""
        };
        bool shift = (State & (KeyboardState.LeftShift | KeyboardState.RightShift)) != 0;
        string shifted = !shift ? plain : key == VirtualKey.Number1 ? "!" : plain.ToUpperInvariant();
        var actual = new LayoutProbeText(shifted);
        return new(scanCode, extended, State, new(plain), new(shifted), new(plain), actual, new(""), actual.Win32Char);
    }
}
