using System.Text;
using Windows.System;
using static Porchlight.Terminal.WinUI.KeyModifiers;
using static Porchlight.Terminal.WinUI.PhysicalKey;

namespace Porchlight.Terminal.WinUI;

// Owned by one uninterrupted period of UI input. Character messages can be
// interleaved across keys, or two can commit for one failed dead-key pair.
internal sealed class TerminalInputCoordinator(SurfaceController owner, IKeyboardLayout layout, long generation)
{
    private const VirtualKey ProcessKey = (VirtualKey)0xe5;
    private const VirtualKey Packet = (VirtualKey)0xe7;
    private const byte AltScanCode = 0x38;

    private sealed class Press(KeyEvent key, bool deferred)
    {
        internal KeyEvent Key = key;
        internal bool Deferred => deferred;
        internal bool ReleaseEligible;
        internal bool ClaimedPaste;
    }

    private readonly Dictionary<int, Press> pressed = [];
    private (char High, int Id) surrogate;
    private bool composingAltNumber;

    private KeyStroke Resolve(KeyStroke key)
    {
        if (key.ScanCode != 0) return key;
        var (scan, extended) = layout.Map(key.Key);
        return key with { ScanCode = scan, Extended = extended || key.Extended };
    }

    internal bool KeyDown(KeyStroke stroke)
    {
        var key = Resolve(stroke);
        if (key.WasDown && pressed.TryGetValue(key.Id, out var prior) && prior.ClaimedPaste) return true;
        var translation = layout.Translate(key.Key, key.ScanCode);
        var mods = translation.Modifiers;
        if (key.Key is ProcessKey or Packet or VirtualKey.LeftWindows or VirtualKey.RightWindows
            || (mods & Super) != 0
            || (key.Key is VirtualKey.Space or VirtualKey.F4 && (mods & (Ctrl | Shift | Alt)) == Alt))
        {
            pressed.Remove(key.Id);
            return false;
        }
        var code = PhysicalKeys.Map(key);
        bool keypad = code is >= Numpad0 and <= NumpadSeparator;
        var modes = keypad ? owner.State.InputModes : TerminalInputModes.None;
        composingAltNumber = !key.Extended && code is >= Numpad0 and <= Numpad9
            && (mods & (Ctrl | Alt)) == Alt && (owner.InputMode == TerminalInputMode.Vt
                || !modes.HasFlag(TerminalInputModes.Win32Input));
        if (composingAltNumber)
        {
            pressed[key.Id] = new(default, false);
            return true;
        }
        bool command = (mods & (Ctrl | Alt)) != 0;
        // Windows can temporarily reverse NumLock for Shift+keypad. The
        // navigation VK is authoritative even if the lock bit is still set.
        bool numeric = (mods & KeyModifiers.NumLock) != 0 && key.Key is not
            (>= VirtualKey.PageUp and <= VirtualKey.Down or VirtualKey.Insert or VirtualKey.Delete or VirtualKey.Clear);
        if (keypad && !numeric) code = PhysicalKeys.Navigation(code);
        bool printable = code is >= Backquote and <= Slash or Space or Unidentified
            || (code is >= Numpad0 and <= NumpadSeparator and not (NumpadEnter or NumpadClear or NumpadClearEntry)
                && !modes.HasFlag(TerminalInputModes.ApplicationKeypad));
        bool deferred = translation.IsDeadKey || translation.IsAltGr || (printable && !command);
        var consumed = mods & (Shift | RightShift);
        if (translation.IsAltGr) consumed |= Ctrl | Alt | RightAlt;
        var ev = new KeyEvent
        {
            Code = code, Action = key.WasDown ? KeyAction.Repeat : KeyAction.Press,
            VirtualKey = (ushort)key.Key, ScanCode = key.ScanCode,
            Modifiers = (ushort)mods, UnshiftedCodepoint = translation.Unshifted,
            ConsumedModifiers = (ushort)consumed,
            UnicodeChar = translation.Character,
            Flags = KeyFlags.HasUnicodeChar | (key.Extended ? KeyFlags.Extended : KeyFlags.None)
        };
        var press = pressed[key.Id] = new(ev, deferred);
        if (key.Key == VirtualKey.V && (mods & (Ctrl | Alt | Super)) == Ctrl
            && owner.RequestPaste(generation, (mods & Shift) != 0))
        {
            press.ClaimedPaste = true;
            return true;
        }
        // Handling PreviewKeyDown suppresses WinUI's CharacterReceived for this press.
        if (deferred) return false;

        char text = (mods & Ctrl) != 0 ? translation.Unshifted : translation.Character;
        bool hasText = printable && !char.IsControl(text) && !char.IsSurrogate(text);
        press.ReleaseEligible = true;
        Send(ev, hasText ? new Rune(text) : null, key.RepeatCount);
        return true;
    }

    internal bool KeyUp(KeyStroke stroke)
    {
        var key = Resolve(stroke);
        if (!pressed.Remove(key.Id, out var press)) return false;
        if (press.ReleaseEligible)
        {
            var release = press.Key;
            release.Action = KeyAction.Release;
            release.Modifiers = (ushort)layout.Translate(key.Key, key.ScanCode).Modifiers;
            owner.SendKey(generation, release, default);
        }
        return true;
    }

    internal bool CharacterReceived(char character, byte scanCode, bool extended, ushort repeatCount)
    {
        int id = KeyStroke.ScanId(scanCode, extended);
        Press? press = null;
        // Windows can attribute the final WM_CHAR to Alt itself, after its release.
        if (composingAltNumber && scanCode is 0 or AltScanCode)
            composingAltNumber = char.IsHighSurrogate(character);
        else if (scanCode != 0)
        {
            if (!pressed.TryGetValue(id, out press)) return false;
            if (!press.Deferred || character is < ' ' or '\x7f') return true;
        }
        var previous = surrogate;
        surrogate = default;
        if (char.IsHighSurrogate(character))
        {
            surrogate = (character, id);
            return true;
        }
        if (!Rune.TryCreate(character, out var scalar) &&
            (previous.Id != id || !Rune.TryCreate(previous.High, character, out scalar))) return true;
        var key = press?.Key ?? default;
        if (press is not null)
        {
            // Ghostty expands supplementary Win32 text only with a matching UTF-16
            // unit on the press. Don't leave an isolated surrogate on the release.
            key.UnicodeChar = character;
            press.Key.UnicodeChar = scalar.IsBmp ? character : (ushort)0;
            press.ReleaseEligible = true;
        }
        Send(key, scalar, repeatCount);
        return true;
    }

    private void Send(KeyEvent key, Rune? text, ushort count)
    {
        Span<byte> utf8 = stackalloc byte[4];
        int length = text?.EncodeToUtf8(utf8) ?? 0;
        owner.SendKey(generation, key, utf8[..length]);
        for (int i = 1; i < count; i++)
        {
            key.Action = KeyAction.Repeat;
            owner.SendKey(generation, key, utf8[..length]);
        }
    }
}
