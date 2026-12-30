using System.Text;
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

[Flags]
internal enum KeyboardState : ushort
{
    None = 0,
    LeftShift = 1 << 0, RightShift = 1 << 1,
    LeftCtrl = 1 << 2, RightCtrl = 1 << 3,
    LeftAlt = 1 << 4, RightAlt = 1 << 5,
    LeftSuper = 1 << 6, RightSuper = 1 << 7,
    CapsLock = 1 << 8, NumLock = 1 << 9
}

internal static class KeyboardStateExtensions
{
    internal static bool HasAltGrChord(this KeyboardState state) =>
        (state & (KeyboardState.LeftCtrl | KeyboardState.RightCtrl | KeyboardState.LeftAlt | KeyboardState.RightAlt))
        == (KeyboardState.LeftCtrl | KeyboardState.RightAlt);
}

internal readonly record struct LayoutProbeText(string Text, bool IsDeadKey = false)
{
    internal ushort Win32Char => IsDeadKey || string.IsNullOrEmpty(Text) ? (ushort)0 : Text[0];

    internal uint FirstPrintableScalar()
    {
        for (int i = 0; i < Text.AsSpan().Length; i++)
            if (Rune.TryGetRuneAt(Text, i, out var rune) && !Rune.IsControl(rune)) return (uint)rune.Value;
        return 0;
    }
}

internal readonly record struct LayoutProbe(
    byte ScanCode, bool Extended, KeyboardState State,
    LayoutProbeText Plain, LayoutProbeText ShiftOnly, LayoutProbeText NoShift,
    LayoutProbeText Actual, LayoutProbeText AltGrNoShift, ushort Win32Char)
{
    internal KeyStroke Resolve(KeyStroke stroke) => stroke with { ScanCode = ScanCode, Extended = Extended };
}

internal interface IKeyboardLayout
{
    KeyboardState ReadModifiers();
    LayoutProbe Probe(VirtualKey key, byte scanCode, bool extended);
}
