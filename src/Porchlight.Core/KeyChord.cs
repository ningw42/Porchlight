namespace Porchlight.Core;

[Flags]
public enum KeyModifiers { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Win = 8 }

// Values are virtual keys, not characters produced by the current keyboard layout.
public enum ShortcutKey : ushort
{
    Backspace = 0x08, Tab = 0x09, Enter = 0x0D, Escape = 0x1B,
    Space = 0x20, PageUp, PageDown, End, Home, Left, Up, Right, Down,
    Insert = 0x2D, Delete,
    D0 = 0x30, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    A = 0x41, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    F1 = 0x70, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    F13, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
    OemSemicolon = 0xBA, OemPlus, OemComma, OemMinus, OemPeriod, OemQuestion, OemTilde,
    OemOpenBrackets = 0xDB, OemPipe, OemCloseBrackets, OemQuotes, Oem8, OemBackslash = 0xE2
}

public readonly record struct KeyChord
{
    public KeyModifiers Modifiers { get; private init; }
    public ShortcutKey Key { get; private init; }

    public string? Warning => (Modifiers, Key) switch
    {
        (var modifiers, _) when modifiers.HasFlag(KeyModifiers.Win) => "Windows may intercept this shortcut.",
        (KeyModifiers.Ctrl, ShortcutKey.C) => "The terminal may not receive copy or interrupt.",
        (KeyModifiers.Ctrl | KeyModifiers.Shift, ShortcutKey.C) => "The terminal may not receive copy.",
        (KeyModifiers.Ctrl or (KeyModifiers.Ctrl | KeyModifiers.Shift), ShortcutKey.V) => "The terminal may not receive paste.",
        _ => null
    };

    public KeyChord(KeyModifiers modifiers, ShortcutKey key) =>
        this = TryCreate(modifiers, key, out var chord) ? chord : throw new ArgumentException("Invalid shortcut chord.");

    internal static bool TryCreate(KeyModifiers modifiers, ShortcutKey key, out KeyChord chord)
    {
        const KeyModifiers required = KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Win;
        chord = default;
        if ((modifiers & ~(required | KeyModifiers.Shift)) != 0 || !Enum.IsDefined(key) ||
            ((modifiers & required) == 0 && key is not (>= ShortcutKey.F1 and <= ShortcutKey.F24))) return false;
        chord = new() { Modifiers = modifiers, Key = key };
        return true;
    }

    public static KeyChord Parse(string text) => TryParse(text, out var chord) ? chord :
        throw new FormatException($"Invalid shortcut chord '{text}'.");

    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = default;
        if (string.IsNullOrEmpty(text) || text.Any(c => c != '+' && !char.IsAsciiLetterOrDigit(c))) return false;
        var parts = text.Split('+');
        var modifiers = KeyModifiers.None;
        foreach (var part in parts[..^1])
        {
            if (part.Length == 0 || !char.IsAsciiLetter(part[0]) || !Enum.TryParse<KeyModifiers>(part, true, out var modifier) ||
                modifier == KeyModifiers.None || (modifiers & modifier) != 0) return false;
            modifiers |= modifier;
        }
        var name = parts[^1];
        if (name.Length == 1 && char.IsAsciiDigit(name[0])) name = "D" + name;
        return name.Length > 0 && char.IsAsciiLetter(name[0]) && Enum.TryParse<ShortcutKey>(name, true, out var key) &&
            TryCreate(modifiers, key, out chord);
    }

    public override string ToString()
    {
        string name = Key is >= ShortcutKey.D0 and <= ShortcutKey.D9 ? ((char)Key).ToString() : Key.ToString();
        return Modifiers == KeyModifiers.None ? name : Modifiers.ToString().Replace(", ", "+") + "+" + name;
    }
}
