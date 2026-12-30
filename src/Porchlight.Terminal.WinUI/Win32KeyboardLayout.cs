using System.Runtime.InteropServices;
using Windows.System;
using static Porchlight.Terminal.WinUI.KeyboardState;

namespace Porchlight.Terminal.WinUI;

internal sealed unsafe partial class Win32KeyboardLayout : IKeyboardLayout
{
    public KeyboardState ReadModifiers()
    {
        byte* state = stackalloc byte[256];
        return GetKeyboardState(state) != 0 ? Modifiers(state) : None;
    }

    private static KeyboardState Modifiers(byte* state)
    {
        bool Down(VirtualKey vk) => (state[(int)vk] & 0x80) != 0;
        KeyboardState mods = None;
        if (Down(VirtualKey.LeftShift)) mods |= LeftShift;
        if (Down(VirtualKey.RightShift)) mods |= RightShift;
        if (Down(VirtualKey.LeftControl)) mods |= LeftCtrl;
        if (Down(VirtualKey.RightControl)) mods |= RightCtrl;
        if (Down(VirtualKey.LeftMenu)) mods |= LeftAlt;
        if (Down(VirtualKey.RightMenu)) mods |= RightAlt;
        // Synthetic input can set only the aggregate key. Never infer an
        // extra left side from the aggregate that accompanies a right key.
        if ((mods & (LeftShift | RightShift)) == 0 && Down(VirtualKey.Shift)) mods |= LeftShift;
        if ((mods & (LeftCtrl | RightCtrl)) == 0 && Down(VirtualKey.Control)) mods |= LeftCtrl;
        if ((mods & (LeftAlt | RightAlt)) == 0 && Down(VirtualKey.Menu)) mods |= LeftAlt;
        if (Down(VirtualKey.LeftWindows)) mods |= LeftSuper;
        if (Down(VirtualKey.RightWindows)) mods |= RightSuper;
        if ((state[(int)VirtualKey.CapitalLock] & 1) != 0) mods |= CapsLock;
        if ((state[(int)VirtualKey.NumberKeyLock] & 1) != 0) mods |= NumLock;
        return mods;
    }

    public LayoutProbe Probe(VirtualKey key, byte scanCode, bool extended)
    {
        var layout = GetKeyboardLayout(0);
        if (scanCode == 0)
        {
            const uint vkToScanEx = 4;
            uint scan = MapVirtualKeyExW((uint)key, vkToScanEx, layout);
            scanCode = (byte)scan;
            extended |= (scan >> 8) == 0xe0;
        }

        byte* state = stackalloc byte[256];
        if (GetKeyboardState(state) == 0) new Span<byte>(state, 256).Clear();
        var mods = Modifiers(state);
        var actual = Translate(state);

        byte* subset = stackalloc byte[256];
        new Span<byte>(subset, 256).Clear();
        var plain = Translate(subset);
        // NoShift retains Caps Lock; ShiftOnly adds just the physical shift state.
        subset[(int)VirtualKey.CapitalLock] = state[(int)VirtualKey.CapitalLock];
        var noShift = Translate(subset);
        foreach (var vk in (ReadOnlySpan<VirtualKey>)[VirtualKey.Shift, VirtualKey.LeftShift, VirtualKey.RightShift])
        {
            subset[(int)vk] = state[(int)vk];
            state[(int)vk] = 0;
        }
        var shiftOnly = Translate(subset);
        var altGrNoShift = mods.HasAltGrChord() ? Translate(state) : new LayoutProbeText("");
        return new(scanCode, extended, mods, plain, shiftOnly, noShift, actual, altGrNoShift);

        LayoutProbeText Translate(byte* keys)
        {
            // Never consume or change the thread's dead-key buffer.
            const uint noStateChange = 0x4;
            const int capacity = 16;
            char* buffer = stackalloc char[capacity];
            int count = ToUnicodeEx((uint)key, scanCode, keys, buffer, capacity, noStateChange, layout);
            return new(new string(buffer, 0, Math.Abs(count)), count < 0);
        }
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
