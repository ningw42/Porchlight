using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Porchlight.App;

public sealed partial class ShortcutRecorder : StackPanel
{
    readonly Flyout flyout;
    readonly ShortcutRow anchor;
    readonly ShortcutPreferences preferences;
    readonly ShortcutAction action;
    ShortcutAction? conflict;
    KeyChord? draft;
    bool previewing, showingDefault;

    internal ShortcutAction? FocusOwner { get; private set; }
    internal string? Acknowledgment { get; private set; }

    internal ShortcutRecorder(ShortcutPreferences preferences, ShortcutRow row, Action closed)
    {
        InitializeComponent();
        this.preferences = preferences;
        anchor = row;
        action = row.Action;
        ActionName.Text = action.Name;
        double scale = new UISettings().TextScaleFactor;
        Width = Math.Min(302 * scale, row.XamlRoot.Size.Width - 48);
        SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width) Reflow(e.NewSize.Width < 270 * scale);
        };
        flyout = new Flyout {
            Content = this, Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            FlyoutPresenterStyle = (Style)Resources["RecorderPresenter"]
        };
        flyout.Opened += (_, _) => RecorderField.Focus(FocusState.Keyboard);
        flyout.Closed += (_, _) =>
        {
            anchor.MarkEditing(false);
            closed();
        };
        Unassign.Visibility = preferences.Bindings[action].Chord != null ? Visibility.Visible : Visibility.Collapsed;
        RestoreDefault.Visibility = preferences.Bindings[action.DefaultChord] == null
            ? Visibility.Visible : Visibility.Collapsed;
        DefaultFeedback();
    }

    internal void Show()
    {
        anchor.MarkEditing(true);
        flyout.ShowAt(anchor);
    }

    internal void Hide() => flyout.Hide();

    void Reflow(bool stack)
    {
        // Keep the normal right-aligned links and buttons, but give each a full line
        // when the available width cannot accommodate their scaled text.
        Grid.SetColumnSpan(ActionName, stack || RestoreDefault.Visibility == Visibility.Collapsed ? 2 : 1);
        Grid.SetColumnSpan(Feedback, stack || conflict == null ? 2 : 1);
        Grid.SetColumnSpan(Unassign, stack ? 3 : 1);
        Place(RestoreDefault, 1, 2);
        Place(OwnerLink, 1, 2);
        Place(CancelShortcut, 1, 3);
        Place(SetShortcut, 2, 3);
        Footer.RowSpacing = stack ? 5 : 0;

        void Place(FrameworkElement element, int column, int columns)
        {
            Grid.SetRow(element, stack ? column : 0);
            Grid.SetColumn(element, stack ? 0 : column);
            Grid.SetColumnSpan(element, stack ? columns : 1);
        }
    }

    internal void RefreshKeyLabels()
    {
        if (previewing) return;
        if (draft is { } candidate) Preview.Text = ShortcutText.Chord(candidate);
        else if (showingDefault) DefaultFeedback();
    }

    void DefaultFeedback()
    {
        if (preferences.Bindings[action.DefaultChord] is { } owner && owner != action) Explain("Default used by", owner);
        else Explain($"Default: {ShortcutText.Chord(action.DefaultChord)}");
        showingDefault = true;
    }

    void Explain(string message, ShortcutAction? owner = null)
    {
        showingDefault = false;
        conflict = owner;
        OwnerLink.Visibility = owner == null ? Visibility.Collapsed : Visibility.Visible;
        OwnerName.Text = owner?.Name ?? "";
        Grid.SetColumnSpan(Feedback, owner == null || Grid.GetRow(OwnerLink) != 0 ? 2 : 1);
        Feedback.Text = message;
        string detail = owner == null ? message : $"{message} {OwnerName.Text}";
        AutomationProperties.SetHelpText(RecorderField, detail);
        if (IsLoaded) FrameworkElementAutomationPeer.CreatePeerForElement(RecorderField)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, detail, "ShortcutFeedback");
    }

    void Record(object sender, KeyRoutedEventArgs e)
    {
        var press = new KeyGesture((ushort)e.OriginalKey, WindowShortcutHook.Modifiers(), e.KeyStatus.WasKeyDown);
        var modifiers = press.Modifiers.Normalize();
        if (e.Key == VirtualKey.Tab && modifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            // Restore the draft before WinUI picks the next focusable control for Shift+Tab.
            EndPreview(sender, e);
            return;
        }
        e.Handled = true;
        var capture = press.Capture(out var candidate);
        if (capture == ShortcutCapture.Ignore || KeyGesture.IsTextInput((ushort)e.Key))
        {
            // AltGr can first arrive as a synthetic left Ctrl. Don't leave its preview on screen.
            if (!press.IsRepeat) EndPreview(sender, e);
            return;
        }
        if (modifiers == KeyModifiers.None && e.Key == VirtualKey.Escape) { Hide(); return; }
        if (modifiers == KeyModifiers.None && e.Key == VirtualKey.Enter) { Accept(); return; }

        previewing = capture == ShortcutCapture.Modifier;
        if (capture == ShortcutCapture.Chord)
        {
            Propose(candidate);
            return;
        }
        SetShortcut.IsEnabled = false;
        if (previewing)
        {
            ShowModifiers(modifiers!.Value);
            Explain("Press a key with the modifiers.");
            return;
        }

        draft = null;
        Preview.Text = "Press a shortcut…";
        Explain(capture == ShortcutCapture.Unsupported ? "Unsupported key." : "Use Ctrl, Alt or Win, or a function key (F1–F24).");
    }

    void ShowModifiers(KeyModifiers modifiers) =>
        Preview.Text = string.Join(" + ", ShortcutText.Modifiers(modifiers)) + " + …";

    void Release(object sender, KeyRoutedEventArgs e)
    {
        if (!previewing) return;
        var remaining = WindowShortcutHook.Modifiers().Normalize();
        if (remaining is null or KeyModifiers.None) EndPreview(sender, e);
        else ShowModifiers(remaining.Value);
    }

    void EndPreview(object sender, RoutedEventArgs args)
    {
        if (!previewing) return;
        previewing = false;
        if (draft is { } candidate) Propose(candidate);
        else
        {
            Preview.Text = "Press a shortcut…";
            DefaultFeedback();
        }
    }

    void Propose(KeyChord candidate)
    {
        Preview.Text = ShortcutText.Chord(candidate);
        draft = candidate;
        var owner = preferences.Bindings[candidate];
        SetShortcut.IsEnabled = owner == null;
        if (owner == null) Explain(candidate.Warning ?? "Press Enter to set this shortcut.");
        else if (owner == action) Explain("This is the current shortcut.");
        else Explain("Already used by", owner);
    }

    void FollowOwner(object sender, RoutedEventArgs e) { FocusOwner = conflict; Hide(); }
    void Cancel(object sender, RoutedEventArgs e) => Hide();
    void Remove(object sender, RoutedEventArgs e) => Commit(null);
    void Restore(object sender, RoutedEventArgs e) => Commit(action.DefaultChord);
    void Set(object sender, RoutedEventArgs e) => Accept();
    void Accept()
    {
        if (SetShortcut.IsEnabled && draft is { } candidate) Commit(candidate);
    }

    void Commit(KeyChord? chord)
    {
        if (Acknowledgment != null) return;
        preferences.Set(action, chord);
        Acknowledgment = chord == null ? "Shortcut unassigned" : chord == action.DefaultChord ? "Default restored" : "Shortcut updated";
        Hide();
    }
}
