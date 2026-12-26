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

    public static ShortcutAction SwitchSidebarMode { get; } = catalog.Define(
        "switch_sidebar_mode", KeyChord.Parse("Ctrl+Shift+S"), RepeatPolicy.SuppressRepeat,
        static operations => operations.ToggleSidebarMode());
}
