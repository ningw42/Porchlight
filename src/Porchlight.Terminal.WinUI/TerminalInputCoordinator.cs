using System.Text;
using Windows.System;
using static Porchlight.Terminal.WinUI.KeyModifiers;
using static Porchlight.Terminal.WinUI.PhysicalKey;

namespace Porchlight.Terminal.WinUI;

// Owned by one uninterrupted period of UI input. Character messages can be
// interleaved across keys, or two can commit for one failed dead-key pair.
internal sealed class TerminalInputCoordinator(SurfaceController owner, IKeyboardLayout layout, long generation,
    Action<Action> post, HashSet<int> claimedShortcuts)
{
    private const VirtualKey ProcessKey = (VirtualKey)0xe5;
    private const VirtualKey Packet = (VirtualKey)0xe7;
    private const byte AltScanCode = 0x38;

    private enum AltNumber { None, Composing, Encoded }

    private sealed class Press
    {
        internal KeyEvent? Deferred;
        // Another down can arrive without its character before KeyUp. Only an
        // accepted press supplies the release identity and Windows character.
        internal KeyEvent? AcceptedPress;
    }

    private readonly Dictionary<int, Press> pressed = [];
    private (char High, int Id) surrogate;
    private AltNumber altNumber;
    private Press? releasedAlt;
    private bool pendingDeadKey;
    private (int Id, string Plain, string ShiftOnly)? deadKeyTarget;

    private void ClearPendingText(int id)
    {
        if (surrogate.Id == id) surrogate = default;
        if (deadKeyTarget?.Id == id) deadKeyTarget = null;
    }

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

    private static KeyModifiers Consumed(LayoutProbe probe, KeyModifiers mods, bool altGr)
    {
        var shift = mods & (Shift | RightShift);
        if (altGr)
        {
            var consumed = Ctrl | Alt | RightAlt;
            if (!string.IsNullOrEmpty(probe.Actual.Text) && probe.Actual.Text != probe.AltGrNoShift.Text) consumed |= shift;
            return consumed;
        }
        return (mods & Ctrl) == 0 && probe.ShiftOnly.FirstPrintableScalar() != 0
            && probe.ShiftOnly.Text != probe.NoShift.Text ? shift : 0;
    }

    internal bool KeyDown(KeyStroke stroke, bool canType)
    {
        var probe = layout.Probe(stroke.Key, stroke.ScanCode, stroke.Extended);
        var key = probe.Resolve(stroke);
        var mods = Modifiers(probe.State);
        bool passThrough = key.Key is ProcessKey or Packet or VirtualKey.LeftWindows or VirtualKey.RightWindows
            || (mods & Super) != 0
            || (key.Key is VirtualKey.Space or VirtualKey.F4 && (mods & (Ctrl | Shift | Alt)) == Alt);
        if (!key.WasDown) claimedShortcuts.Remove(key.Id);
        else if (claimedShortcuts.Contains(key.Id)) return true;
        if (passThrough || !key.WasDown || !pressed.TryGetValue(key.Id, out var press))
        {
            altNumber = AltNumber.None;
            releasedAlt = null;
            ClearPendingText(key.Id);
            if (passThrough)
            {
                pressed.Remove(key.Id);
                return false;
            }
            press = pressed[key.Id] = new();
        }

        var code = PhysicalKeys.Map(key);
        // The navigation VK is authoritative even when Shift reverses NumLock.
        if (!key.Extended && key.Key is (>= VirtualKey.PageUp and <= VirtualKey.Down
            or VirtualKey.Insert or VirtualKey.Delete or VirtualKey.Clear))
            code = PhysicalKeys.Navigation(code);
        bool altDigit = !key.Extended && code is >= Numpad0 and <= Numpad9 && (mods & (Ctrl | Alt)) == Alt;
        bool command = (mods & (Ctrl | Alt)) != 0;
        bool printable = code is >= Backquote and <= Slash or Space or Unidentified
            or >= Numpad0 and <= NumpadSeparator and not (NumpadEnter or NumpadClear or NumpadClearEntry);
        bool altGr = probe.State.HasAltGrChord() && (probe.Actual.IsDeadKey || probe.Actual.FirstPrintableScalar() != 0);
        bool deferred = printable && (!command || altGr);
        if (!deferred && code is not (ShiftLeft or ShiftRight or ControlLeft or ControlRight or AltLeft or AltRight
            or PhysicalKey.CapsLock or PhysicalKey.NumLock or ScrollLock))
        {
            pendingDeadKey = false;
            deadKeyTarget = null;
        }
        if (!key.WasDown && key.Key is VirtualKey.C or VirtualKey.V && (mods & (Ctrl | Alt)) == Ctrl)
        {
            // A synchronous host can pump another down before this one returns.
            claimedShortcuts.Add(key.Id);
            bool shift = (mods & Shift) != 0;
            if (key.Key == VirtualKey.C ? owner.RequestCopy(generation, shift) : owner.RequestPaste(generation, shift))
                return true;
            claimedShortcuts.Remove(key.Id);
        }

        if (!canType)
        {
            pressed.Remove(key.Id);
            return false;
        }

        var ev = new KeyEvent
        {
            Code = code, Action = key.WasDown ? KeyAction.Repeat : KeyAction.Press,
            VirtualKey = (ushort)key.Key, ScanCode = key.ScanCode,
            Modifiers = (ushort)mods, UnshiftedCodepoint = probe.Plain.FirstPrintableScalar(),
            ConsumedModifiers = printable ? (ushort)Consumed(probe, mods, altGr) : (ushort)0,
            UnicodeChar = probe.Win32Char,
            Flags = KeyFlags.HasUnicodeChar | (key.Extended ? KeyFlags.Extended : KeyFlags.None)
        };
        if (altDigit) ev.Flags |= KeyFlags.AltNumpadCandidate;
        // Handling PreviewKeyDown suppresses WinUI's CharacterReceived for this press.
        if (deferred)
        {
            // A repeat can overtake the initial character. Keep that press
            // until its physical text commits, not just a flushed accent.
            if (press.Deferred is not { Action: KeyAction.Press }) press.Deferred = ev;
            // Only the next printable press can consume the accent. If it
            // ends without text, the accent is still pending for another key.
            // Repeating the dead key itself can flush the accent too.
            if (pendingDeadKey && deadKeyTarget is null)
                deadKeyTarget = (key.Id, probe.Plain.Text, probe.ShiftOnly.Text);
            if (probe.Actual.IsDeadKey) pendingDeadKey = true;
            return false;
        }

        press.Deferred = null;
        Send(press, ev, printable ? probe.ShiftOnly.PrintableUtf8() : [], key.RepeatCount);
        return true;
    }

    internal bool KeyUp(KeyStroke stroke)
    {
        var key = stroke;
        if (stroke.ScanCode == 0)
        {
            var probe = layout.Probe(stroke.Key, 0, stroke.Extended);
            key = probe.Resolve(stroke);
        }
        ClearPendingText(key.Id);
        bool claimed = claimedShortcuts.Remove(key.Id);
        if (!pressed.Remove(key.Id, out var press)) return claimed;
        if (key.ScanCode == AltScanCode && altNumber == AltNumber.Encoded)
        {
            // A scan-zero commit has no physical identity. Only deduplicate it
            // immediately after a tracked Alt release, never on a later UI turn.
            altNumber = AltNumber.None;
            releasedAlt = press;
            post(() => { if (releasedAlt == press) releasedAlt = null; });
        }
        if (press.AcceptedPress is { } release)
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
        if (scanCode != 0 && claimedShortcuts.Contains(id)) return true;
        Press? press = null;
        KeyEvent key = default;
        // Windows can attribute the final WM_CHAR to Alt itself, after its release.
        if (scanCode is 0 or AltScanCode && releasedAlt is not null)
        {
            if (!char.IsHighSurrogate(character)) releasedAlt = null;
            return true;
        }
        if (scanCode is 0 or AltScanCode && altNumber == AltNumber.Composing)
        {
            if (!char.IsHighSurrogate(character)) altNumber = AltNumber.None;
        }
        else if (scanCode != 0)
        {
            if (!pressed.TryGetValue(id, out press)) return false;
            if (press.Deferred is not { } deferred || character is < ' ' or '\x7f') return true;
            key = deferred;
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
        if (press is not null)
        {
            // A failed pair commits the accent first, then the ordinary physical key.
            if (deadKeyTarget is { } expected && expected.Id == id)
            {
                pendingDeadKey = false;
                deadKeyTarget = null;
                string text = scalar.ToString();
                if (text != expected.Plain && text != expected.ShiftOnly) key.Flags |= KeyFlags.ComposedText;
            }
            if (!key.Flags.HasFlag(KeyFlags.ComposedText))
                press.Deferred = key with { Action = KeyAction.Repeat };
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
            if (sent && key.Action == KeyAction.Press && press is not null) press.AcceptedPress = key;
            if (outcome.HasFlag(KeyOutcome.AltNumpad)) altNumber = AltNumber.Composing;
            else if (sent && key.Flags.HasFlag(KeyFlags.AltNumpadCandidate)) altNumber = AltNumber.Encoded;
            key.Action = KeyAction.Repeat;
        }
    }
}
