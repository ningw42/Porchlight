using System.Collections.Immutable;

namespace Porchlight.Core;

public enum RepeatPolicy { SuppressRepeat, AllowRepeat }
public enum ShortcutGroup { Tabs, Spaces, Agents, Window }

public sealed record ShortcutLabel(ShortcutGroup Group, string Name, string Description)
{
    public bool Matches(string[] words, out bool explain)
    {
        explain = false;
        foreach (var word in words)
        {
            if (Name.Contains(word, StringComparison.OrdinalIgnoreCase) || Group.ToString().Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Description.Contains(word, StringComparison.OrdinalIgnoreCase)) return false;
            explain = true;
        }
        return true;
    }
}

public sealed class ShortcutAction
{
    public string Id { get; }
    public KeyChord DefaultChord { get; }
    public ShortcutLabel Label { get; }
    public RepeatPolicy Repeat { get; }
    internal Action<WindowOperations> Invoke { get; }

    ShortcutAction(string id, KeyChord chord, ShortcutLabel label, RepeatPolicy repeat, Action<WindowOperations> invoke)
    {
        Id = id;
        DefaultChord = chord;
        Label = label;
        Repeat = repeat;
        Invoke = invoke;
    }

    internal sealed class Catalog
    {
        public ImmutableArray<ShortcutAction> All { get; private set; } = [];

        public ShortcutAction Define(string id, KeyChord chord, ShortcutLabel label, RepeatPolicy repeat, Action<WindowOperations> invoke)
        {
            if (All.Any(action => action.Id == id || action.DefaultChord == chord))
                throw new InvalidOperationException($"Duplicate shortcut ID or default chord: {id} ({chord}).");
            var action = new ShortcutAction(id, chord, label, repeat, invoke);
            All = All.Add(action);
            return action;
        }
    }
}

public static class ShortcutActions
{
    static readonly ShortcutAction.Catalog catalog = new();
    public static ImmutableArray<ShortcutAction> All => catalog.All;

    static ShortcutAction Define(string id, string chord, ShortcutLabel label, Action<WindowOperations> invoke) =>
        catalog.Define(id, KeyChord.Parse(chord), label, RepeatPolicy.SuppressRepeat, invoke);

    public static ShortcutAction CreateTab { get; } = Define(
        "create_tab", "Ctrl+Shift+T",
        new(ShortcutGroup.Tabs, "New tab", "Open a new tab in the current space."), static operations => operations.CreateTab());
    public static ShortcutAction CloseCurrentTab { get; } = Define(
        "close_current_tab", "Ctrl+Shift+W",
        new(ShortcutGroup.Tabs, "Close current tab", "Close the selected tab and its sessions."), static operations => operations.CloseCurrentTab());
    public static ShortcutAction PreviousTab { get; } = Define(
        "previous_tab", "Ctrl+Shift+Left",
        new(ShortcutGroup.Tabs, "Previous tab", "Move left in the tab strip."), static operations => operations.SelectPreviousTab());
    public static ShortcutAction NextTab { get; } = Define(
        "next_tab", "Ctrl+Shift+Right",
        new(ShortcutGroup.Tabs, "Next tab", "Move right in the tab strip."), static operations => operations.SelectNextTab());

    public static ShortcutAction CreateSpace { get; } = Define(
        "create_space", "Ctrl+Shift+N",
        new(ShortcutGroup.Spaces, "New space", "Create a space on the current machine."), static operations => operations.CreateSpaceOnCurrentMachine());
    public static ShortcutAction PreviousSpace { get; } = Define(
        "previous_space", "Ctrl+Shift+Up",
        new(ShortcutGroup.Spaces, "Previous space", "Move up the list of spaces."), static operations => operations.SelectPreviousSpace());
    public static ShortcutAction NextSpace { get; } = Define(
        "next_space", "Ctrl+Shift+Down",
        new(ShortcutGroup.Spaces, "Next space", "Move down the list of spaces."), static operations => operations.SelectNextSpace());

    public static ShortcutAction PreviousAgent { get; } = Define(
        "previous_agent", "Ctrl+Shift+Alt+Up",
        new(ShortcutGroup.Agents, "Previous agent", "Move up the list of agents."), static operations => operations.SelectPreviousAgent());
    public static ShortcutAction NextAgent { get; } = Define(
        "next_agent", "Ctrl+Shift+Alt+Down",
        new(ShortcutGroup.Agents, "Next agent", "Move down the list of agents."), static operations => operations.SelectNextAgent());

    public static ShortcutAction OpenSettings { get; } = Define(
        "open_settings", "Ctrl+OemComma",
        new(ShortcutGroup.Window, "Open Settings", "Open the Settings window."), static operations => operations.OpenSettings());
    public static ShortcutAction ToggleSidebar { get; } = Define(
        "toggle_sidebar", "Ctrl+Shift+B",
        new(ShortcutGroup.Window, "Show or hide sidebar", "Toggle the main window sidebar."), static operations => operations.ToggleSidebar());
    public static ShortcutAction SwitchSidebarMode { get; } = Define(
        "switch_sidebar_mode", "Ctrl+Shift+S",
        new(ShortcutGroup.Window, "Switch sidebar mode", "Switch between Spaces and Agents."), static operations => operations.ToggleSidebarMode());
}
