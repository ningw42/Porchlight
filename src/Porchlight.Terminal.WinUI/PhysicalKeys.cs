using Windows.System;
using static Porchlight.Terminal.WinUI.PhysicalKey;

namespace Porchlight.Terminal.WinUI;

internal static class PhysicalKeys
{
    private const VirtualKey OemClear = (VirtualKey)0xfe;

    // PC AT Set 1, not the character assigned by the active keyboard layout.
    // Ten ABI identities have no distinct Windows scan code or VK: Fn, FnLock,
    // NumpadBackspace, NumpadParenLeft/Right and NumpadMemoryAdd/Clear/Recall/
    // Store/Subtract. Keep the ordinary key or committed text Windows reports.
    private static ReadOnlySpan<PhysicalKey> Main =>
    [
        Unidentified, Escape, Digit1, Digit2, Digit3, Digit4, Digit5, Digit6,
        Digit7, Digit8, Digit9, Digit0, Minus, Equal, Backspace, Tab,
        Q, W, E, R, T, Y, U, I, O, P, BracketLeft, BracketRight, Enter, ControlLeft, A, S,
        D, F, G, H, J, K, L, Semicolon, Quote, Backquote, ShiftLeft, Backslash, Z, X, C, V,
        B, N, M, Comma, Period, Slash, ShiftRight, NumpadMultiply, AltLeft, Space, CapsLock,
        F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, Pause, ScrollLock,
        Numpad7, Numpad8, Numpad9, NumpadSubtract, Numpad4, Numpad5, Numpad6, NumpadAdd,
        Numpad1, Numpad2, Numpad3, Numpad0, NumpadDecimal, PrintScreen, Unidentified, IntlBackslash, F11, F12, NumpadEqual
    ];

    internal static PhysicalKey Map(KeyStroke key)
    {
        if (key.Key == VirtualKey.NumberKeyLock) return NumLock;
        if (key.Key == VirtualKey.Pause) return Pause;
        return key.Id switch
        {
            < 0x5a => Main[key.Id],
            0x63 => Help,
            >= 0x64 and <= 0x6e => F13 + (uint)(key.Id - 0x64),
            0x70 => KanaMode, 0x73 => IntlRo, 0x76 => F24, 0x79 => PhysicalKey.Convert, 0x7b => NonConvert,
            0x7d => IntlYen, 0x7e => NumpadComma,
            0x11c => NumpadEnter, 0x11d => ControlRight, 0x135 => NumpadDivide, 0x137 => PrintScreen,
            0x138 => AltRight, 0x13b => Help, 0x145 => NumLock, 0x146 => Pause,
            0x147 => Home, 0x148 => ArrowUp, 0x149 => PageUp, 0x14b => ArrowLeft, 0x14d => ArrowRight,
            0x14f => End, 0x150 => ArrowDown, 0x151 => PageDown, 0x152 => Insert, 0x153 => Delete,
            0x15b => MetaLeft, 0x15c => MetaRight, 0x15d => ContextMenu,
            _ => FromVirtualKey(key.Key)
        };
    }

    private static PhysicalKey FromVirtualKey(VirtualKey key) => key switch
    {
        >= VirtualKey.A and <= VirtualKey.Z => A + (uint)(key - VirtualKey.A),
        >= VirtualKey.Number0 and <= VirtualKey.Number9 => Digit0 + (uint)(key - VirtualKey.Number0),
        >= VirtualKey.F1 and <= VirtualKey.F24 => F1 + (uint)(key - VirtualKey.F1),
        >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => Numpad0 + (uint)(key - VirtualKey.NumberPad0),
        VirtualKey.Back => Backspace, VirtualKey.Enter => Enter, VirtualKey.Tab => Tab,
        VirtualKey.Space => Space, VirtualKey.Escape => Escape, VirtualKey.Snapshot => PrintScreen,
        VirtualKey.Insert => Insert, VirtualKey.Delete => Delete, VirtualKey.Home => Home, VirtualKey.End => End,
        VirtualKey.PageUp => PageUp, VirtualKey.PageDown => PageDown, VirtualKey.Up => ArrowUp,
        VirtualKey.Down => ArrowDown, VirtualKey.Left => ArrowLeft, VirtualKey.Right => ArrowRight,
        VirtualKey.Shift or VirtualKey.LeftShift => ShiftLeft, VirtualKey.RightShift => ShiftRight,
        VirtualKey.Control or VirtualKey.LeftControl => ControlLeft, VirtualKey.RightControl => ControlRight,
        VirtualKey.Menu or VirtualKey.LeftMenu => AltLeft, VirtualKey.RightMenu => AltRight,
        VirtualKey.Add => NumpadAdd, VirtualKey.Subtract => NumpadSubtract, VirtualKey.Multiply => NumpadMultiply,
        VirtualKey.Divide => NumpadDivide, VirtualKey.Decimal => NumpadDecimal, VirtualKey.Separator => NumpadSeparator,
        VirtualKey.Help => Help, VirtualKey.Clear => NumpadClear, OemClear => NumpadClearEntry,
        _ => Unidentified
    };

    internal static PhysicalKey Navigation(PhysicalKey key) => key switch
    {
        Numpad0 => NumpadInsert, Numpad1 => NumpadEnd, Numpad2 => NumpadDown, Numpad3 => NumpadPageDown,
        Numpad4 => NumpadLeft, Numpad5 => NumpadBegin, Numpad6 => NumpadRight, Numpad7 => NumpadHome,
        Numpad8 => NumpadUp, Numpad9 => NumpadPageUp, NumpadDecimal => NumpadDelete,
        _ => key
    };
}
