using System.Runtime.InteropServices;

namespace Porchlight.Terminal.WinUI;

// Porchlight.Terminal/KeyCodes.inc, not Win32 virtual keys or Ghostty ordinals.
internal enum PhysicalKey : uint
{
    Unidentified = 0, Backquote = 1, Backslash = 2, BracketLeft = 3, BracketRight = 4, Comma = 5,
    Digit0 = 6, Digit1 = 7, Digit2 = 8, Digit3 = 9, Digit4 = 10, Digit5 = 11, Digit6 = 12, Digit7 = 13,
    Digit8 = 14, Digit9 = 15, Equal = 16, IntlBackslash = 17, IntlRo = 18, IntlYen = 19, A = 20, B = 21,
    C = 22, D = 23, E = 24, F = 25, G = 26, H = 27, I = 28, J = 29, K = 30, L = 31, M = 32, N = 33, O = 34,
    P = 35, Q = 36, R = 37, S = 38, T = 39, U = 40, V = 41, W = 42, X = 43, Y = 44, Z = 45, Minus = 46,
    Period = 47, Quote = 48, Semicolon = 49, Slash = 50, AltLeft = 51, AltRight = 52, Backspace = 53,
    CapsLock = 54, ContextMenu = 55, ControlLeft = 56, ControlRight = 57, Enter = 58, MetaLeft = 59,
    MetaRight = 60, ShiftLeft = 61, ShiftRight = 62, Space = 63, Tab = 64, Convert = 65, KanaMode = 66,
    NonConvert = 67, Delete = 68, End = 69, Help = 70, Home = 71, Insert = 72, PageDown = 73, PageUp = 74,
    ArrowDown = 75, ArrowLeft = 76, ArrowRight = 77, ArrowUp = 78, NumLock = 79, Numpad0 = 80,
    Numpad1 = 81, Numpad2 = 82, Numpad3 = 83, Numpad4 = 84, Numpad5 = 85, Numpad6 = 86, Numpad7 = 87,
    Numpad8 = 88, Numpad9 = 89, NumpadAdd = 90, NumpadBackspace = 91, NumpadClear = 92,
    NumpadClearEntry = 93, NumpadComma = 94, NumpadDecimal = 95, NumpadDivide = 96, NumpadEnter = 97,
    NumpadEqual = 98, NumpadMemoryAdd = 99, NumpadMemoryClear = 100, NumpadMemoryRecall = 101,
    NumpadMemoryStore = 102, NumpadMemorySubtract = 103, NumpadMultiply = 104, NumpadParenLeft = 105,
    NumpadParenRight = 106, NumpadSubtract = 107, NumpadSeparator = 108, NumpadUp = 109, NumpadDown = 110,
    NumpadRight = 111, NumpadLeft = 112, NumpadBegin = 113, NumpadHome = 114, NumpadEnd = 115,
    NumpadInsert = 116, NumpadDelete = 117, NumpadPageUp = 118, NumpadPageDown = 119, Escape = 120,
    F1 = 121, F2 = 122, F3 = 123, F4 = 124, F5 = 125, F6 = 126, F7 = 127, F8 = 128, F9 = 129, F10 = 130,
    F11 = 131, F12 = 132, F13 = 133, F14 = 134, F15 = 135, F16 = 136, F17 = 137, F18 = 138, F19 = 139,
    F20 = 140, F21 = 141, F22 = 142, F23 = 143, F24 = 144, Fn = 145, FnLock = 146, PrintScreen = 147,
    ScrollLock = 148, Pause = 149,
}

internal enum KeyAction : uint { Press, Repeat, Release }

[Flags]
internal enum KeyFlags : ushort
{
    None = 0, Extended = 1, Composing = 2, HasUnicodeChar = 4,
    AllowWin32Input = 8, ComposedText = 16, AltNumpadCandidate = 32
}

[Flags]
internal enum KeyOutcome : uint
{
    None = 0, ScrollToBottom = 1, AltNumpad = 2, SuppressedRepeat = 4
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct KeyEvent
{
    public PhysicalKey Code;
    public KeyAction Action;
    public uint UnshiftedCodepoint;
    public ushort Modifiers, ConsumedModifiers;
    public byte* Text;
    public nuint TextLength;
    public ushort VirtualKey, ScanCode, UnicodeChar;
    public KeyFlags Flags;
}
