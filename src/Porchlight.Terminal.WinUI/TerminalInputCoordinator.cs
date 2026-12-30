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

    private sealed class Press
    {
        internal KeyEvent Key;
        internal bool Deferred;
        // Another down can arrive without its character before KeyUp. Only an
        // accepted event supplies the release identity and Windows character.
        internal KeyEvent? Accepted;
        internal bool ClaimedPaste;
        internal (string Plain, string ShiftOnly)? FromDeadKey;
    }

    private readonly Dictionary<int, Press> pressed = [];
    private (char High, int Id) surrogate;
    private enum AltNumber { None, Composing, Encoded }
    private AltNumber altNumber;
    private bool pendingDeadKey;

    private static KeyModifiers Modifiers(KeyboardState state)
    {
        KeyModifiers mods = 0;
        if ((state & KeyboardState.LeftShift) != 0) mods |= Shift;
        if ((state & KeyboardState.RightShift) != 0) mods |= Shift | RightShift;
        if ((state & KeyboardState.LeftCtrl) != 0) mods |= Ctrl;
        if ((state & KeyboardState.RightCtrl) != 0) mods |= Ctrl | RightCtrl;
        if ((state & KeyboardState.LeftAlt) != 0) mods |= Alt;
        if ((state & KeyboardState.RightAlt) != 0) mods |= Alt | RightAlt;
        if ((state & KeyboardState.LeftSuper) != 0) mods |= Super;
        if ((state & KeyboardState.RightSuper) != 0) mods |= Super | RightSuper;
        if ((state & KeyboardState.CapsLock) != 0) mods |= KeyModifiers.CapsLock;
        if ((state & KeyboardState.NumLock) != 0) mods |= KeyModifiers.NumLock;
        return mods;
    }

    private static uint PrintableScalar(string text) =>
        !string.IsNullOrEmpty(text) && Rune.TryGetRuneAt(text, 0, out var rune) && !Rune.IsControl(rune) ? (uint)rune.Value : 0;

    private static KeyModifiers Consumed(LayoutProbe probe, KeyModifiers mods, bool altGr)
    {
        var shift = mods & (Shift | RightShift);
        if (altGr)
        {
            var consumed = Ctrl | Alt | RightAlt;
            if (probe.Actual.Text.Length != 0 && probe.Actual.Text != probe.AltGrNoShift.Text) consumed |= shift;
            return consumed;
        }
        return (mods & (Ctrl | Super)) == 0 && PrintableScalar(probe.ShiftOnly.Text) != 0
            && probe.ShiftOnly.Text != probe.NoShift.Text ? shift : 0;
    }

    internal bool KeyDown(KeyStroke stroke)
    {
        var probe = layout.Probe(stroke.Key, stroke.ScanCode, stroke.Extended);
        var key = stroke with { ScanCode = probe.ScanCode, Extended = probe.Extended };
        var mods = Modifiers(probe.State);
        if (key.Key is ProcessKey or Packet or VirtualKey.LeftWindows or VirtualKey.RightWindows
            || (mods & Super) != 0
            || (key.Key is VirtualKey.Space or VirtualKey.F4 && (mods & (Ctrl | Shift | Alt)) == Alt))
        {
            if (surrogate.Id == key.Id) surrogate = default;
            pressed.Remove(key.Id);
            return false;
        }
        if (!key.WasDown || !pressed.TryGetValue(key.Id, out var press))
            press = pressed[key.Id] = new();
        if (press.ClaimedPaste) return true;
        var code = PhysicalKeys.Map(key);
        // The navigation VK is authoritative even when Shift reverses NumLock.
        if (!key.Extended && key.Key is (>= VirtualKey.PageUp and <= VirtualKey.Down
            or VirtualKey.Insert or VirtualKey.Delete or VirtualKey.Clear))
            code = PhysicalKeys.Navigation(code);
        bool altDigit = !key.Extended && code is >= Numpad0 and <= Numpad9 && (mods & (Ctrl | Alt)) == Alt;
        if (!altDigit) altNumber = AltNumber.None;
        bool command = (mods & (Ctrl | Alt)) != 0;
        bool printable = code is >= Backquote and <= Slash or Space or Unidentified
            or >= Numpad0 and <= NumpadSeparator and not (NumpadEnter or NumpadClear or NumpadClearEntry);
        bool altGr = probe.State.HasAltGrChord() && (probe.Actual.IsDeadKey || PrintableScalar(probe.Actual.Text) != 0);
        bool deferred = printable && !altDigit && (!command || probe.Actual.IsDeadKey || altGr);
        var ev = new KeyEvent
        {
            Code = code, Action = key.WasDown ? KeyAction.Repeat : KeyAction.Press,
            VirtualKey = (ushort)key.Key, ScanCode = key.ScanCode,
            Modifiers = (ushort)mods, UnshiftedCodepoint = PrintableScalar(probe.Plain.Text),
            ConsumedModifiers = printable ? (ushort)Consumed(probe, mods, altGr) : (ushort)0,
            UnicodeChar = probe.Win32Char,
            Flags = KeyFlags.HasUnicodeChar | (key.Extended ? KeyFlags.Extended : KeyFlags.None)
        };
        if (altDigit) ev.Flags |= KeyFlags.AltNumpadCandidate;
        press.Key = ev;
        press.Deferred = deferred;
        if (!key.WasDown && key.Key == VirtualKey.V && (mods & (Ctrl | Alt | Super)) == Ctrl
            && owner.RequestPaste(generation, (mods & Shift) != 0))
        {
            press.ClaimedPaste = true;
            return true;
        }
        // Handling PreviewKeyDown suppresses WinUI's CharacterReceived for this press.
        if (deferred)
        {
            // Transfer the pending accent to just this press: another key's
            // character may arrive before the composition commits.
            if (!key.WasDown && pendingDeadKey)
            {
                press.FromDeadKey = (probe.Plain.Text, probe.ShiftOnly.Text);
                pendingDeadKey = false;
            }
            else if (probe.Actual.IsDeadKey) pendingDeadKey = true;
            return false;
        }

        var text = printable && PrintableScalar(probe.ShiftOnly.Text) != 0
            ? Encoding.UTF8.GetBytes(probe.ShiftOnly.Text) : [];
        Send(press, ev, text, key.RepeatCount);
        return true;
    }

    internal bool KeyUp(KeyStroke stroke)
    {
        var key = stroke;
        if (stroke.ScanCode == 0)
        {
            var probe = layout.Probe(stroke.Key, 0, stroke.Extended);
            key = stroke with { ScanCode = probe.ScanCode, Extended = probe.Extended };
        }
        if (surrogate.Id == key.Id) surrogate = default;
        if (!pressed.Remove(key.Id, out var press)) return false;
        if (press.Accepted is { } release)
        {
            release.Action = KeyAction.Release;
            release.Modifiers = (ushort)Modifiers(layout.ReadModifiers());
            release.ConsumedModifiers = 0;
            if (char.IsSurrogate((char)release.UnicodeChar)) release.UnicodeChar = 0;
            owner.SendKey(generation, release, default);
        }
        return true;
    }

    internal bool CharacterReceived(char character, byte scanCode, bool extended, ushort repeatCount)
    {
        int id = KeyStroke.ScanId(scanCode, extended);
        Press? press = null;
        // Windows can attribute the final WM_CHAR to Alt itself, after its release.
        if (altNumber != AltNumber.None && scanCode is 0 or AltScanCode)
        {
            bool encoded = altNumber == AltNumber.Encoded;
            if (!char.IsHighSurrogate(character)) altNumber = AltNumber.None;
            if (encoded) return true;
        }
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
            // A failed pair commits the accent first, then the ordinary physical key.
            if (press.FromDeadKey is { } expected)
            {
                press.FromDeadKey = null;
                string text = scalar.ToString();
                if (text != expected.Plain && text != expected.ShiftOnly) key.Flags |= KeyFlags.ComposedText;
            }
            // Ghostty expands supplementary Win32 text only with a matching UTF-16 unit.
            key.UnicodeChar = character;
        }
        Span<byte> utf8 = stackalloc byte[4];
        Send(press, key, utf8[..scalar.EncodeToUtf8(utf8)], repeatCount);
        return true;
    }

    private void Send(Press? press, KeyEvent key, ReadOnlySpan<byte> utf8, ushort count)
    {
        for (int i = 0; i < count; i++)
        {
            var (sent, outcome) = owner.SendKey(generation, key, utf8);
            if (sent && press is not null) press.Accepted = key;
            if (outcome.HasFlag(KeyOutcome.AltNumpad)) altNumber = AltNumber.Composing;
            else if (sent && key.Flags.HasFlag(KeyFlags.AltNumpadCandidate)) altNumber = AltNumber.Encoded;
            key.Action = KeyAction.Repeat;
        }
    }
}
