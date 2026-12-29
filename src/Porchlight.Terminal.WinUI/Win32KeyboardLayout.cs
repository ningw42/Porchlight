using System.Runtime.InteropServices;
using Windows.System;
using static Porchlight.Terminal.WinUI.KeyModifiers;

namespace Porchlight.Terminal.WinUI;

internal sealed unsafe partial class Win32KeyboardLayout : IKeyboardLayout
{
    public (byte ScanCode, bool Extended) Map(VirtualKey key)
    {
        const uint vkToScanEx = 4;
        uint scan = MapVirtualKeyExW((uint)key, vkToScanEx, GetKeyboardLayout(0));
        return ((byte)scan, (scan >> 8) == 0xe0);
    }

    public LayoutKey Translate(VirtualKey key, byte scanCode)
    {
        byte* state = stackalloc byte[256];
        if (GetKeyboardState(state) == 0) return default;
        bool Down(VirtualKey vk) => (state[(int)vk] & 0x80) != 0;
        KeyModifiers mods = 0;
        if (Down(VirtualKey.Shift) || Down(VirtualKey.LeftShift)) mods |= Shift;
        if (Down(VirtualKey.RightShift)) mods |= Shift | RightShift;
        if (Down(VirtualKey.Control) || Down(VirtualKey.LeftControl)) mods |= Ctrl;
        if (Down(VirtualKey.RightControl)) mods |= Ctrl | RightCtrl;
        if (Down(VirtualKey.Menu) || Down(VirtualKey.LeftMenu)) mods |= Alt;
        if (Down(VirtualKey.RightMenu)) mods |= Alt | RightAlt;
        if (Down(VirtualKey.LeftWindows)) mods |= Super;
        if (Down(VirtualKey.RightWindows)) mods |= Super | RightSuper;
        if ((state[(int)VirtualKey.CapitalLock] & 1) != 0) mods |= CapsLock;
        if ((state[(int)VirtualKey.NumberKeyLock] & 1) != 0) mods |= NumLock;

        var layout = GetKeyboardLayout(0);
        char* buffer = stackalloc char[8];
        // Probe the layout without consuming or changing the thread's dead-key buffer.
        const uint noStateChange = 0x4;
        int count = ToUnicodeEx((uint)key, scanCode, state, buffer, 8, noStateChange, layout);
        char character = count > 0 ? buffer[count - 1] : '\0';
        bool altGr = Down(VirtualKey.LeftControl) && Down(VirtualKey.RightMenu)
            && !Down(VirtualKey.RightControl) && !Down(VirtualKey.LeftMenu)
            && (count < 0 || !char.IsControl(character));
        new Span<byte>(state, 256).Clear();
        int plain = ToUnicodeEx((uint)key, scanCode, state, buffer, 8, noStateChange, layout);
        char unshifted = plain == 1 && !char.IsControl(*buffer) && !char.IsSurrogate(*buffer) ? *buffer : '\0';
        return new(mods, unshifted, character, count < 0, altGr);
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetKeyboardLayout(uint thread);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetKeyboardState(byte* state);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint MapVirtualKeyExW(uint key, uint mapType, nint layout);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ToUnicodeEx(uint key, uint scanCode, byte* state, char* buffer, int length, uint flags, nint layout);
}
