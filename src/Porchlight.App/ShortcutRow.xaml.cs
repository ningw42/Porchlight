using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core;

namespace Porchlight.App;

public sealed partial class ShortcutRow : Button
{
    bool editing;
    internal ShortcutAction Action { get; }

    internal ShortcutRow(ShortcutAction action)
    {
        InitializeComponent();
        Action = action;
        ActionName.Text = action.Name;
        Explanation.Text = action.Description;
        AutomationProperties.SetAutomationId(this, $"Shortcut_{action.Id}");
        GotFocus += (_, _) => UpdateActiveCue();
        LostFocus += (_, _) => UpdateActiveCue();
        SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 440;
            Grid.SetColumnSpan(Label, narrow ? 2 : 1);
            Grid.SetRow(BindingView, narrow ? 1 : 0);
            Grid.SetColumn(BindingView, narrow ? 0 : 1);
            Grid.SetColumnSpan(BindingView, narrow ? 2 : 1);
        };
    }

    void UpdateActiveCue() => ActiveCue.Visibility = editing || FocusState == FocusState.Keyboard ? Visibility.Visible : Visibility.Collapsed;

    internal void MarkEditing(bool editing)
    {
        this.editing = editing;
        UpdateActiveCue();
        AutomationProperties.SetItemStatus(this, editing ? "Editing" : "");
    }

    internal bool Filter(string[] words, bool include, bool first)
    {
        if (!include || !Action.Matches(words, out bool explain))
        {
            Visibility = Visibility.Collapsed;
            return false;
        }
        Visibility = Visibility.Visible;
        Divider.Visibility = first ? Visibility.Collapsed : Visibility.Visible;
        Explanation.Visibility = explain ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(this, explain ? Action.Description : "");
        ShortcutText.Highlight(ActionName, words);
        if (explain) ShortcutText.Highlight(Explanation, words);
        return true;
    }

    internal void Display(ShortcutMap map)
    {
        var binding = map[Action];
        BindingView.Children.Clear();
        string summary = "";
        if (binding.Unassigned)
        {
            summary = UnassignedLabel.Text;
            BindingView.Children.Add(Unassigned);
        }
        else if (binding.Modified)
        {
            summary = binding.Chord != null ? "Custom" : $"Default used by {map[Action.DefaultChord]!.Name}";
            Status.Text = summary;
            BindingView.Children.Add(Status);
        }
        if (binding.Chord is { } chord)
        {
            summary = (binding.Modified ? summary + ", " : "") + ShortcutText.Chord(chord);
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
                // WrapPanel.HorizontalSpacing also adds space after the last child.
                if (BindingView.Children.Count > 0) cap.Margin = new Thickness(5, 0, 0, 0);
                BindingView.Children.Add(cap);
                first = false;
            }
        }
        AutomationProperties.SetName(this, $"{Action.Name}, {summary}");
    }
}
