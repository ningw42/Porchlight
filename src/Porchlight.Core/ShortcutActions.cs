using System.Collections.Immutable;

namespace Porchlight.Core;

public enum RepeatPolicy { SuppressRepeat, AllowRepeat }

public sealed class ShortcutAction
{
    public string Id { get; }
    public KeyChord DefaultChord { get; }
    public RepeatPolicy Repeat { get; }
    internal Action<WindowOperations> Invoke { get; }

    ShortcutAction(string id, KeyChord chord, RepeatPolicy repeat, Action<WindowOperations> invoke)
    {
        Id = id;
        DefaultChord = chord;
        Repeat = repeat;
        Invoke = invoke;
    }

    internal sealed class Catalog
    {
        public ImmutableArray<ShortcutAction> All { get; private set; } = [];

        public ShortcutAction Define(string id, KeyChord chord, RepeatPolicy repeat, Action<WindowOperations> invoke)
        {
            if (All.Any(action => action.Id == id || action.DefaultChord == chord))
                throw new InvalidOperationException($"Duplicate shortcut ID or default chord: {id} ({chord}).");
            var action = new ShortcutAction(id, chord, repeat, invoke);
            All = All.Add(action);
            return action;
        }
    }
}

public static class ShortcutActions
{
    static readonly ShortcutAction.Catalog catalog = new();
    public static ImmutableArray<ShortcutAction> All => catalog.All;

    static ShortcutAction Define(string id, string chord, Action<WindowOperations> invoke) =>
        catalog.Define(id, KeyChord.Parse(chord), RepeatPolicy.SuppressRepeat, invoke);

    public static ShortcutAction CreateTab { get; } = Define(
        "create_tab", "Ctrl+Shift+T", static operations => operations.CreateTab());
    public static ShortcutAction CloseCurrentTab { get; } = Define(
        "close_current_tab", "Ctrl+Shift+W", static operations => operations.CloseCurrentTab());
    public static ShortcutAction PreviousTab { get; } = Define(
        "previous_tab", "Ctrl+Shift+Left", static operations => operations.SelectPreviousTab());
    public static ShortcutAction NextTab { get; } = Define(
        "next_tab", "Ctrl+Shift+Right", static operations => operations.SelectNextTab());

    public static ShortcutAction CreateSpace { get; } = Define(
        "create_space", "Ctrl+Shift+N", static operations => operations.CreateSpaceOnCurrentMachine());
    public static ShortcutAction PreviousSpace { get; } = Define(
        "previous_space", "Ctrl+Shift+Up", static operations => operations.SelectPreviousSpace());
    public static ShortcutAction NextSpace { get; } = Define(
        "next_space", "Ctrl+Shift+Down", static operations => operations.SelectNextSpace());

    public static ShortcutAction PreviousAgent { get; } = Define(
        "previous_agent", "Ctrl+Shift+Alt+Up", static operations => operations.SelectPreviousAgent());
    public static ShortcutAction NextAgent { get; } = Define(
        "next_agent", "Ctrl+Shift+Alt+Down", static operations => operations.SelectNextAgent());

    public static ShortcutAction OpenSettings { get; } = Define(
        "open_settings", "Ctrl+OemComma", static operations => operations.OpenSettings());
    public static ShortcutAction ToggleSidebar { get; } = Define(
        "toggle_sidebar", "Ctrl+Shift+B", static operations => operations.ToggleSidebar());
    public static ShortcutAction SwitchSidebarMode { get; } = Define(
        "switch_sidebar_mode", "Ctrl+Shift+S", static operations => operations.ToggleSidebarMode());
}
