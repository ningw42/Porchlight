using System.Collections.Frozen;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

[Flags]
public enum RawKeyModifiers { None = 0, LeftControl = 1, RightControl = 2, LeftAlt = 4, RightAlt = 8, Shift = 16, Win = 32 }
public readonly record struct KeyGesture(ushort VirtualKey, RawKeyModifiers Modifiers, bool IsRepeat);
public enum KeyDisposition { PassThrough, Consumed }

public sealed class WindowShortcutChrome
{
    public required Action<WindowTransition> ApplyTransition { get; init; }
    public required Action DismissBackstage { get; init; }
    public required Action<MachineId> ExpandMachine { get; init; }
    public required Action SwitchSidebarMode { get; init; }
    public required Action<Action> RunPreservingFocus { get; init; }
}

public sealed class ShortcutMap
{
    readonly FrozenDictionary<KeyChord, ShortcutAction> bindings;
    ShortcutMap(Dictionary<KeyChord, ShortcutAction> actions) => bindings = actions.ToFrozenDictionary();
    public static ShortcutMap Empty { get; } = new([]);

    public static ShortcutMap Resolve(ShortcutSettings settings)
    {
        var actions = new Dictionary<KeyChord, ShortcutAction>();
        foreach (var action in settings.Actions)
            if (!settings.Overrides.ContainsKey(action)) actions.Add(action.DefaultChord, action);
        foreach (var (action, chord) in settings.Overrides)
            if (chord is { } key) actions[key] = action;
        return new(actions);
    }

    public ShortcutAction? this[KeyChord chord] => bindings.GetValueOrDefault(chord);
}

public sealed class WindowShortcuts(WindowSelection selection, AgentRoster roster, WindowShortcutChrome chrome,
    ShortcutMap? bindings = null)
{
    public ShortcutMap Bindings { get; private set; } = bindings ?? ShortcutMap.Empty;
    public void ApplyBindings(ShortcutMap bindings) => Bindings = bindings;

    public KeyDisposition HandleKey(in KeyGesture gesture)
    {
        var raw = gesture.Modifiers;
        const RawKeyModifiers altGr = RawKeyModifiers.LeftControl | RawKeyModifiers.RightAlt;
        if ((raw & (altGr | RawKeyModifiers.RightControl | RawKeyModifiers.LeftAlt)) == altGr)
            return KeyDisposition.PassThrough;

        var modifiers = KeyModifiers.None;
        if ((raw & (RawKeyModifiers.LeftControl | RawKeyModifiers.RightControl)) != 0) modifiers |= KeyModifiers.Ctrl;
        if ((raw & (RawKeyModifiers.LeftAlt | RawKeyModifiers.RightAlt)) != 0) modifiers |= KeyModifiers.Alt;
        if ((raw & RawKeyModifiers.Shift) != 0) modifiers |= KeyModifiers.Shift;
        if ((raw & RawKeyModifiers.Win) != 0) modifiers |= KeyModifiers.Win;
        var key = (ShortcutKey)gesture.VirtualKey;
        if (!KeyChord.CanBind(modifiers, key) || Bindings[new(modifiers, key)] is not { } action)
            return KeyDisposition.PassThrough;

        if (gesture.IsRepeat && action.Repeat == RepeatPolicy.SuppressRepeat) return KeyDisposition.Consumed;
        if (action.Execute(selection, roster) is { } effect) Apply(action, effect);
        return KeyDisposition.Consumed;
    }

    void Apply(ShortcutAction action, ShortcutEffect effect)
    {
        if (action.Focus == FocusPolicy.Preserve) chrome.RunPreservingFocus(Update);
        else Update();

        void Update()
        {
            // Never uncover the outgoing pane on the way to a new selection.
            if (effect.Transition is { } transition) chrome.ApplyTransition(transition);
            effect.Update?.Invoke(chrome);
            if (action.Backstage == BackstagePolicy.Dismiss) chrome.DismissBackstage();
        }
    }
}
