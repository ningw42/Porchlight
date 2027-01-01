using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Porchlight.Core;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using static Porchlight.Core.ShortcutActions;

namespace Porchlight.App;

internal sealed record ShortcutText(string Group, string Name, string Description)
{
    // Display copy only. Identity, order, defaults and execution come from ShortcutActions.
    static readonly Dictionary<ShortcutAction, ShortcutText> Labels = new()
    {
        [CreateTab] = new("Tabs", "New tab", "Open a new tab in the current space."),
        [CloseCurrentTab] = new("Tabs", "Close current tab", "Close the selected tab and its sessions."),
        [PreviousTab] = new("Tabs", "Previous tab", "Move left in the tab strip."),
        [NextTab] = new("Tabs", "Next tab", "Move right in the tab strip."),
        [CreateSpace] = new("Spaces", "New space", "Create a space on the current machine."),
        [PreviousSpace] = new("Spaces", "Previous space", "Move up the list of spaces."),
        [NextSpace] = new("Spaces", "Next space", "Move down the list of spaces."),
        [PreviousAgent] = new("Agents", "Previous agent", "Move up the list of agents."),
        [NextAgent] = new("Agents", "Next agent", "Move down the list of agents."),
        [OpenSettings] = new("Window", "Open Settings", "Open the Settings window."),
        [ToggleSidebar] = new("Window", "Show or hide sidebar", "Toggle the main window sidebar."),
        [SwitchSidebarMode] = new("Window", "Switch sidebar mode", "Switch between Spaces and Agents.")
    };

    internal static ShortcutText For(ShortcutAction action) => Labels[action];

    internal bool Matches(string[] words, out bool explain)
    {
        explain = false;
        foreach (var word in words)
        {
            if (Name.Contains(word, StringComparison.OrdinalIgnoreCase) || Group.Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Description.Contains(word, StringComparison.OrdinalIgnoreCase)) return false;
            explain = true;
        }
        return true;
    }

    internal static void Highlight(TextBlock block, string[] words)
    {
        block.TextHighlighters.Clear();
        var highlight = new TextHighlighter();
        foreach (var word in words)
        {
            int i = 0;
            while ((i = block.Text.IndexOf(word, i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                highlight.Ranges.Add(new TextRange { StartIndex = i, Length = word.Length });
                i += word.Length;
            }
        }
        if (highlight.Ranges.Count > 0) block.TextHighlighters.Add(highlight);
    }

    internal static IEnumerable<string> Modifiers(KeyModifiers modifiers)
    {
        if (modifiers.HasFlag(KeyModifiers.Ctrl)) yield return "Ctrl";
        if (modifiers.HasFlag(KeyModifiers.Shift)) yield return "Shift";
        if (modifiers.HasFlag(KeyModifiers.Alt)) yield return "Alt";
        if (modifiers.HasFlag(KeyModifiers.Win)) yield return "Win";
    }

    internal static string Chord(KeyChord chord) => string.Join("+", Modifiers(chord.Modifiers).Append(Key(chord.Key)));

    internal static string Key(ShortcutKey key)
    {
        if (key is >= ShortcutKey.D0 and <= ShortcutKey.D9) return ((char)key).ToString();
        if (key < ShortcutKey.OemSemicolon) return key.ToString();
        // VK_TO_CHAR uses the active layout without consuming a pending dead key.
        var label = (char)PInvoke.MapVirtualKey((uint)key, MAP_VIRTUAL_KEY_TYPE.MAPVK_VK_TO_CHAR);
        return char.IsControl(label) ? key.ToString()[3..] : label.ToString();
    }
}
