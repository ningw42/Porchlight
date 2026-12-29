using Windows.System;

namespace Porchlight.Terminal.WinUI;

[Flags]
internal enum KeyModifiers : ushort
{
    Shift = 1, Ctrl = 2, Alt = 4, Super = 8, CapsLock = 16, NumLock = 32,
    RightShift = 64, RightCtrl = 128, RightAlt = 256, RightSuper = 512
}

internal readonly record struct KeyStroke(VirtualKey Key, byte ScanCode, bool Extended = false,
    ushort RepeatCount = 1, bool WasDown = false)
{
    // Set-1 make codes occupy two byte-sized banks. Reserve a third for unmappable VKs.
    internal int Id => ScanCode == 0 ? 0x200 + (byte)Key : ScanId(ScanCode, Extended);
    internal static int ScanId(byte code, bool extended) => code + (extended ? 0x100 : 0);
}

internal readonly record struct LayoutKey(KeyModifiers Modifiers, char Unshifted, char Character,
    bool IsDeadKey = false, bool IsAltGr = false);

internal interface IKeyboardLayout
{
    (byte ScanCode, bool Extended) Map(VirtualKey key);
    LayoutKey Translate(VirtualKey key, byte scanCode);
}
