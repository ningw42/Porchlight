using System.Collections.Immutable;

namespace Porchlight.Core;

public enum RepeatPolicy { SuppressRepeat, AllowRepeat }
public enum BackstagePolicy { Keep, Dismiss }
public enum FocusPolicy { Preserve, ActionControlled }

internal delegate WindowTransition? ShortcutExecution(WindowSelection selection, AgentRoster roster, WindowShortcutChrome chrome);

public sealed class ShortcutAction
{
    public string Id { get; }
    public KeyChord DefaultChord { get; }
    public RepeatPolicy Repeat { get; }
    public BackstagePolicy Backstage { get; }
    public FocusPolicy Focus { get; }
    internal ShortcutExecution Execute { get; }
    internal Func<WindowSelection, AgentRoster, bool>? CanExecute { get; }

    ShortcutAction(string id, KeyChord chord, RepeatPolicy repeat, BackstagePolicy backstage, FocusPolicy focus,
        ShortcutExecution execute, Func<WindowSelection, AgentRoster, bool>? canExecute)
    {
        Id = id;
        DefaultChord = chord;
        Repeat = repeat;
        Backstage = backstage;
        Focus = focus;
        Execute = execute;
        CanExecute = canExecute;
    }

    internal sealed class Catalog
    {
        public ImmutableArray<ShortcutAction> All { get; private set; } = [];

        public ShortcutAction Define(string id, KeyChord chord, RepeatPolicy repeat, BackstagePolicy backstage, FocusPolicy focus,
            ShortcutExecution execute, Func<WindowSelection, AgentRoster, bool>? canExecute = null)
        {
            if (All.Any(action => action.Id == id || action.DefaultChord == chord))
                throw new InvalidOperationException($"Duplicate shortcut ID or default chord: {id} ({chord}).");
            var action = new ShortcutAction(id, chord, repeat, backstage, focus, execute, canExecute);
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
        "switch_sidebar_mode", KeyChord.Parse("Ctrl+Shift+S"), RepeatPolicy.SuppressRepeat, BackstagePolicy.Keep,
        FocusPolicy.Preserve, (_, _, chrome) => { chrome.SwitchSidebarMode(); return null; });
}
