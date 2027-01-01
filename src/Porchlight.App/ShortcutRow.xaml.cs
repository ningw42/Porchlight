using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class ShortcutRow : Button
{
    internal ShortcutAction Action { get; }
    readonly ShortcutText text;

    internal ShortcutRow(ShortcutAction action)
    {
        InitializeComponent();
        Action = action;
        text = ShortcutText.For(action);
        ActionName.Text = text.Name;
        Explanation.Text = text.Description;
        AutomationProperties.SetAutomationId(this, $"Shortcut_{action.Id}");
        GotFocus += (_, _) => Emphasize();
        LostFocus += (_, _) => Emphasize();
        PointerEntered += (_, _) => Emphasize();
        PointerExited += (_, _) => Emphasize();
        SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 440;
            Grid.SetColumnSpan(Label, narrow ? 2 : 1);
            Grid.SetRow(BindingView, narrow ? 1 : 0);
            Grid.SetColumn(BindingView, narrow ? 0 : 1);
            Grid.SetColumnSpan(BindingView, narrow ? 2 : 1);
        };
    }

    void Emphasize() => Emphasis.Visibility = IsPointerOver || FocusState != FocusState.Unfocused ? Visibility.Visible : Visibility.Collapsed;

    internal void MarkEditing(bool editing)
    {
        Editing.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(this, editing ? "Editing" : "");
    }

    internal bool Filter(string[] words, bool include, bool first)
    {
        if (!include || !text.Matches(words, out bool explain))
        {
            Visibility = Visibility.Collapsed;
            return false;
        }
        Visibility = Visibility.Visible;
        Divider.Visibility = first ? Visibility.Collapsed : Visibility.Visible;
        Explanation.Visibility = explain ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(this, explain ? text.Description : "");
        ShortcutText.Highlight(ActionName, words);
        if (explain) ShortcutText.Highlight(Explanation, words);
        return true;
    }

    internal void Display(ShortcutMap map)
    {
        var binding = map[Action];
        string state = !binding.Modified ? "" : binding.Unassigned ? "Unassigned" : binding.Chord != null ? "Custom"
            : $"Default used by {ShortcutText.For(map[Action.DefaultChord]!).Name}";
        Status.Text = state;
        Status.Visibility = state.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Keys.Children.Clear();
        Keys.Children.Add(Status);
        string summary = state;
        if (binding.Chord is { } chord)
        {
            summary = (state.Length == 0 ? "" : state + ", ") + ShortcutText.Chord(chord);
            string key = chord.Key switch
            {
                ShortcutKey.Left => "←", ShortcutKey.Up => "↑", ShortcutKey.Right => "→", ShortcutKey.Down => "↓",
                _ => ShortcutText.Key(chord.Key)
            };
            bool first = true;
            foreach (var name in ShortcutText.Modifiers(chord.Modifiers).Append(key))
            {
                var cap = (StackPanel)((DataTemplate)Resources["Keycap"]).LoadContent();
                if (first) ((TextBlock)cap.FindName("Plus")).Visibility = Visibility.Collapsed;
                ((TextBlock)cap.FindName("KeyName")).Text = name;
                Keys.Children.Add(cap);
                first = false;
            }
        }
        AutomationProperties.SetName(this, $"{text.Name}, {summary}");
    }
}
