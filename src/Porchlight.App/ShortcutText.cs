using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Porchlight.Core;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Porchlight.App;

internal static class ShortcutText
{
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
        return char.IsControl(label) ? $"OEM {key.ToString()[3..]}" : label.ToString();
    }
}
