using System.Collections.Immutable;

namespace Porchlight.Core;

public enum RepeatPolicy { SuppressRepeat, AllowRepeat }
public enum BackstagePolicy { Keep, Dismiss }
public enum FocusPolicy { Preserve, ActionControlled }

internal sealed record ShortcutEffect(WindowTransition? Transition = null, Action<WindowShortcutChrome>? Update = null);

public sealed class ShortcutAction
{
    public string Id { get; }
    public KeyChord DefaultChord { get; }
    public RepeatPolicy Repeat { get; }
    public BackstagePolicy Backstage { get; }
    public FocusPolicy Focus { get; }
    internal Func<WindowSelection, AgentRoster, ShortcutEffect?> Execute { get; }

    ShortcutAction(string id, KeyChord chord, RepeatPolicy repeat, BackstagePolicy backstage, FocusPolicy focus,
        Func<WindowSelection, AgentRoster, ShortcutEffect?> execute)
    {
        Id = id;
        DefaultChord = chord;
        Repeat = repeat;
        Backstage = backstage;
        Focus = focus;
        Execute = execute;
    }

    internal sealed class Catalog
    {
        public ImmutableArray<ShortcutAction> All { get; private set; } = [];

        public ShortcutAction Define(string id, KeyChord chord, RepeatPolicy repeat, BackstagePolicy backstage, FocusPolicy focus,
            Func<WindowSelection, AgentRoster, ShortcutEffect?> execute)
        {
            if (All.Any(action => action.Id == id || action.DefaultChord == chord))
                throw new InvalidOperationException($"Duplicate shortcut ID or default chord: {id} ({chord}).");
            var action = new ShortcutAction(id, chord, repeat, backstage, focus, execute);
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
        FocusPolicy.Preserve, (_, _) => new(Update: chrome => chrome.SwitchSidebarMode()));
}
