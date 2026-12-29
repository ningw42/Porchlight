using Windows.System;

namespace Porchlight.Terminal.WinUI.Tests;

internal sealed class FakeKeyboardLayout : IKeyboardLayout
{
    internal const VirtualKey OemQuote = (VirtualKey)0xde;
    internal KeyModifiers Modifiers { get; set; }
    public (byte ScanCode, bool Extended) Map(VirtualKey key) => key == VirtualKey.Up ? ((byte)0x48, true) : default;

    public LayoutKey Translate(VirtualKey key, byte scanCode)
    {
        const KeyModifiers altGr = KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.RightAlt;
        if (Modifiers == altGr && key is VirtualKey.Q or VirtualKey.E)
            return new(Modifiers, key == VirtualKey.Q ? 'q' : 'e', key == VirtualKey.Q ? '@' : '€', IsAltGr: true);
        if (key == OemQuote) return new(Modifiers, '\'', '\0', IsDeadKey: true, IsAltGr: Modifiers == altGr);
        char plain = key switch
        {
            >= VirtualKey.A and <= VirtualKey.Z => char.ToLowerInvariant((char)key),
            >= VirtualKey.Number0 and <= VirtualKey.Number9 => (char)key,
            VirtualKey.Space => ' ',
            _ => '\0'
        };
        bool shift = (Modifiers & KeyModifiers.Shift) != 0;
        return new(Modifiers, plain, shift ? char.ToUpperInvariant(plain) : plain);
    }
}
