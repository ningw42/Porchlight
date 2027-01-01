using System.Collections.Frozen;
using Porchlight.Core.Configuration;

namespace Porchlight.Core;

[Flags]
public enum RawKeyModifiers { None = 0, LeftControl = 1, RightControl = 2, LeftAlt = 4, RightAlt = 8, Shift = 16, Win = 32 }
public enum ShortcutCapture { Ignore, Modifier, Unsupported, NeedsModifier, Chord }

public static class RawKeyModifierExtensions
{
    // Null means AltGr text input, distinct from a key with no modifiers.
    public static KeyModifiers? Normalize(this RawKeyModifiers raw)
    {
        const RawKeyModifiers altGr = RawKeyModifiers.LeftControl | RawKeyModifiers.RightAlt;
        if ((raw & (altGr | RawKeyModifiers.RightControl | RawKeyModifiers.LeftAlt)) == altGr) return null;

        var result = KeyModifiers.None;
        if ((raw & (RawKeyModifiers.LeftControl | RawKeyModifiers.RightControl)) != 0) result |= KeyModifiers.Ctrl;
        if ((raw & (RawKeyModifiers.LeftAlt | RawKeyModifiers.RightAlt)) != 0) result |= KeyModifiers.Alt;
        if ((raw & RawKeyModifiers.Shift) != 0) result |= KeyModifiers.Shift;
        if ((raw & RawKeyModifiers.Win) != 0) result |= KeyModifiers.Win;
        return result;
    }
}

public readonly record struct KeyGesture(ushort VirtualKey, RawKeyModifiers Modifiers, bool IsRepeat)
{
    const ushort Shift = 0x10, Control = 0x11, Alt = 0x12, LeftWin = 0x5B, RightWin = 0x5C;
    const ushort LeftShift = 0xA0, RightAlt = 0xA5, ProcessKey = 0xE5, Packet = 0xE7;

    public static bool IsTextInput(ushort key) => key is ProcessKey or Packet;

    internal KeyChord? Chord => Modifiers.Normalize() is { } modifiers && KeyChord.TryCreate(modifiers, (ShortcutKey)VirtualKey, out var chord)
        ? chord : null;

    public ShortcutCapture Capture(out KeyChord chord)
    {
        chord = default;
        if (IsRepeat || Modifiers.Normalize() == null || IsTextInput(VirtualKey)) return ShortcutCapture.Ignore;
        if (VirtualKey is Shift or Control or Alt or LeftWin or RightWin or >= LeftShift and <= RightAlt) return ShortcutCapture.Modifier;
        if (Chord is not { } candidate)
            return Enum.IsDefined((ShortcutKey)VirtualKey) ? ShortcutCapture.NeedsModifier : ShortcutCapture.Unsupported;
        chord = candidate;
        return ShortcutCapture.Chord;
    }
}
public enum KeyDisposition { PassThrough, Consumed }

public readonly record struct ShortcutBinding(KeyChord? Chord, bool Modified, bool Unassigned);

public sealed class ShortcutMap
{
    readonly FrozenDictionary<KeyChord, ShortcutAction> bindings;
    readonly FrozenDictionary<ShortcutAction, ShortcutBinding> effective;

    ShortcutMap(Dictionary<KeyChord, ShortcutAction> actions, ShortcutSettings settings)
    {
        bindings = actions.ToFrozenDictionary();
        // Invert only after applying overrides: a displaced default has no effective chord.
        var chords = actions.ToDictionary(pair => pair.Value, pair => (KeyChord?)pair.Key);
        effective = settings.Actions.ToFrozenDictionary(action => action, action =>
        {
            var chord = chords.GetValueOrDefault(action);
            return new ShortcutBinding(chord, chord != action.DefaultChord, chord == null && settings.Overrides(action));
        });
    }

    public static ShortcutMap Empty { get; } = new([], new([]));

    public static ShortcutMap Resolve(ShortcutSettings settings)
    {
        var actions = new Dictionary<KeyChord, ShortcutAction>();
        foreach (var action in settings.Actions)
            if (!settings.Overrides(action)) actions.Add(action.DefaultChord, action);
        foreach (var (action, chord) in settings.Bindings) actions[chord] = action;
        return new(actions, settings);
    }

    public ShortcutBinding this[ShortcutAction action] => effective[action];
    public ShortcutAction? this[KeyChord chord] => bindings.GetValueOrDefault(chord);
}

public sealed class WindowShortcuts(WindowOperations operations, ShortcutMap? bindings = null)
{
    public ShortcutMap Bindings { get; private set; } = bindings ?? ShortcutMap.Empty;
    public void ApplyBindings(ShortcutMap bindings) => Bindings = bindings;

    public KeyDisposition HandleKey(in KeyGesture gesture)
    {
        if (gesture.Chord is not { } chord || Bindings[chord] is not { } action)
            return KeyDisposition.PassThrough;

        if (gesture.IsRepeat && action.Repeat == RepeatPolicy.SuppressRepeat) return KeyDisposition.Consumed;
        action.Invoke(operations);
        return KeyDisposition.Consumed;
    }
}
