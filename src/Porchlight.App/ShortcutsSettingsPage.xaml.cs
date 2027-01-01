using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Porchlight.Core;
using Windows.System;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Porchlight.App;

public sealed partial class ShortcutsSettingsPage : Page
{
    sealed record Group(StackPanel Panel, TextBlock Heading, List<ShortcutRow> Rows);
    readonly List<Group> groups = [];
    readonly List<ShortcutRow> results = [];
    ShortcutPreferences preferences = null!;
    HKL displayedLayout;
    ShortcutRecorder? recorder;
    ContentDialog? resetDialog;
    readonly DispatcherTimer acknowledgmentTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public ShortcutsSettingsPage()
    {
        InitializeComponent();
        foreach (var category in ShortcutActions.All.GroupBy(a => a.Group))
        {
            var panel = (StackPanel)((DataTemplate)Resources["ShortcutGroup"]).LoadContent();
            var heading = (TextBlock)panel.FindName("Heading");
            heading.Text = category.Key.ToString();
            ((FontIcon)panel.FindName("Glyph")).Glyph = category.Key switch
            {
                ShortcutGroup.Tabs => "\uE8F9", ShortcutGroup.Spaces => "\uE8B7",
                ShortcutGroup.Agents => "\uE716", ShortcutGroup.Window => "\uE78B",
                _ => throw new ArgumentOutOfRangeException()
            };
            var card = (StackPanel)panel.FindName("Rows");
            var group = new Group(panel, heading, []);
            foreach (var action in category)
            {
                var row = new ShortcutRow(action);
                row.Click += (_, _) => Edit(row);
                card.Children.Add(row);
                group.Rows.Add(row);
            }
            groups.Add(group);
            Groups.Children.Add(panel);
        }
        // Filter synchronously so clearing search cannot scroll a just-focused conflict owner away.
        ShortcutSearch.TextChanging += (_, _) => ChangeFilter();
        acknowledgmentTimer.Tick += (_, _) => ClearAcknowledgment();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        preferences = (ShortcutPreferences)e.Parameter;
        Refresh();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => Dismiss();

    internal void RefreshKeyboardLayout()
    {
        if (!IsLoaded || displayedLayout == PInvoke.GetKeyboardLayout(0)) return;
        RefreshKeyLabels();
        recorder?.RefreshKeyLabels();
    }

    void RefreshKeyLabels()
    {
        displayedLayout = PInvoke.GetKeyboardLayout(0);
        foreach (var row in groups.SelectMany(g => g.Rows)) row.Display(preferences.Bindings);
    }

    int ModifiedActionCount => ShortcutActions.All.Count(action => preferences.Bindings[action].Modified);

    void Refresh()
    {
        RefreshKeyLabels();
        int count = ModifiedActionCount;
        ModifiedCount.Value = count;
        AutomationProperties.SetName(Modified, $"Modified, {count}");
        ResetShortcuts.IsEnabled = count > 0;
        Filter();
    }

    void ChangeFilter(object? sender = null, RoutedEventArgs? args = null)
    {
        Filter();
        ShortcutResults.ChangeView(null, 0, null, true);
    }

    void Filter()
    {
        var words = SearchWords;
        bool modified = Modified.IsChecked == true;
        results.Clear();
        foreach (var group in groups)
        {
            int start = results.Count;
            foreach (var row in group.Rows)
                if (row.Filter(words, !modified || preferences.Bindings[row.Action].Modified, start == results.Count)) results.Add(row);
            group.Panel.Visibility = results.Count == start ? Visibility.Collapsed : Visibility.Visible;
            ShortcutText.Highlight(group.Heading, words);
        }
        Empty.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = !modified ? "No matching actions" : ModifiedActionCount == 0 ? "No modified shortcuts" : "No modified actions match";
    }

    string[] SearchWords => ShortcutSearch.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    void ShowAllClicked(object sender, RoutedEventArgs args)
    {
        Modified.IsChecked = false;
        if (ShortcutSearch.Text.Length == 0) ChangeFilter();
        else ShortcutSearch.Text = "";
        ShortcutSearch.Focus(FocusState.Keyboard);
    }

    internal void HandleFindShortcut(KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.F || WindowShortcutHook.Modifiers().Normalize() != KeyModifiers.Ctrl ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is not ToolTip)) return;
        e.Handled = true;
        ShortcutSearch.Focus(FocusState.Keyboard);
        ShortcutSearch.SelectAll();
    }

    void NavigateResults(object sender, KeyRoutedEventArgs e)
    {
        if (WindowShortcutHook.Modifiers() != RawKeyModifiers.None) return;
        if (ShortcutSearch.FocusState != FocusState.Unfocused)
        {
            if (e.Key == VirtualKey.Escape) ShortcutSearch.Text = "";
            else if (results.Count == 0) return;
            else if (e.Key == VirtualKey.Down) results[0].Focus(FocusState.Keyboard);
            else if (e.Key == VirtualKey.Enter)
            {
                var first = results[0];
                if (first.TransformToVisual(ShortcutResults).TransformPoint(default).Y < 0)
                {
                    ShortcutResults.ChangeView(null, 0, null, true);
                    ShortcutResults.UpdateLayout();
                }
                Edit(first);
            }
            else return;
        }
        else if (FocusManager.GetFocusedElement(XamlRoot) is ShortcutRow row)
        {
            int index = results.IndexOf(row);
            switch (e.Key)
            {
                case VirtualKey.Up when index == 0: ShortcutSearch.Focus(FocusState.Keyboard); break;
                case VirtualKey.Up: results[index - 1].Focus(FocusState.Keyboard); break;
                case VirtualKey.Down: results[Math.Min(index + 1, results.Count - 1)].Focus(FocusState.Keyboard); break;
                case VirtualKey.Home: results[0].Focus(FocusState.Keyboard); break;
                case VirtualKey.End: results[^1].Focus(FocusState.Keyboard); break;
                default: return;
            }
        }
        else return;
        e.Handled = true;
    }

    void Edit(ShortcutRow row)
    {
        if (recorder != null || resetDialog != null) return;
        ClearAcknowledgment();
        recorder = new(preferences, row, () => RecorderClosed(row));
        recorder.Show();
    }

    void RecorderClosed(ShortcutRow row)
    {
        if (recorder == null) return;
        var closed = recorder;
        recorder = null;
        if (closed.Acknowledgment is { } message)
        {
            Refresh();
            Acknowledge(message);
        }
        if (closed.FocusOwner is { } owner)
        {
            bool clearModified = Modified.IsChecked == true && !preferences.Bindings[owner].Modified;
            if (clearModified) Modified.IsChecked = false;
            if (!owner.Matches(SearchWords, out _)) ShortcutSearch.Text = "";
            else if (clearModified) Filter();
            ShortcutResults.UpdateLayout();
            row = results.Single(r => r.Action == owner);
            row.StartBringIntoView();
        }
        // Let WinUI use the last input device, not the device that opened the recorder.
        if (results.Contains(row)) row.Focus(FocusState.Programmatic);
        else ShortcutSearch.Focus(FocusState.Programmatic);
    }

    async void ResetClicked(object sender, RoutedEventArgs args)
    {
        if (resetDialog != null || recorder != null) return;
        int count = ModifiedActionCount;
        string scope = count == 1 ? "1 modified shortcut will return to its default."
            : $"All {count} modified shortcuts will return to their defaults.";
        if (results.Count(row => preferences.Bindings[row.Action].Modified) < count)
            scope += " This includes changes outside the current results.";
        resetDialog = new ContentDialog {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "Reset all shortcuts?",
            Content = scope,
            PrimaryButtonText = "Reset all", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
        };
        // Disabling a focused Reset moves focus into the list and scrolls it. Block re-entry
        // only while WinUI exposes the button again before ShowAsync has returned.
        resetDialog.Closing += (_, _) => ResetShortcuts.IsEnabled = false;
        var answer = await resetDialog.ShowAsync();
        if (resetDialog == null) return;
        resetDialog = null;
        if (answer != ContentDialogResult.Primary)
        {
            ResetShortcuts.IsEnabled = true;
            ResetShortcuts.Focus(FocusState.Keyboard);
            return;
        }
        preferences.ResetAll();
        Modified.IsChecked = false;
        Refresh();
        ShortcutResults.ChangeView(null, 0, null, true);
        ShortcutSearch.Focus(FocusState.Keyboard);
        Acknowledge("All shortcuts reset");
    }

    void Acknowledge(string message)
    {
        ChangeMessage.Text = message;
        Acknowledgment.Visibility = Visibility.Visible;
        FrameworkElementAutomationPeer.CreatePeerForElement(ChangeMessage)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, message, "ShortcutChange");
        acknowledgmentTimer.Start();
    }

    void ClearAcknowledgment()
    {
        acknowledgmentTimer.Stop();
        Acknowledgment.Visibility = Visibility.Collapsed;
    }

    internal void Dismiss()
    {
        ClearAcknowledgment();
        var open = recorder;
        recorder = null;
        open?.Hide();
        var dialog = resetDialog;
        resetDialog = null;
        dialog?.Hide();
    }
}
