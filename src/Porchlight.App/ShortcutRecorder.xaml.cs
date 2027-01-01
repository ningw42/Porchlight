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
    bool previewing;

    internal ShortcutAction? FocusOwner { get; private set; }
    internal string? Acknowledgment { get; private set; }

    internal ShortcutRecorder(ShortcutPreferences preferences, ShortcutRow row, Action closed)
    {
        InitializeComponent();
        this.preferences = preferences;
        anchor = row;
        action = row.Action;
        ActionName.Text = action.Label.Name;
        Width = Math.Min(302 * new UISettings().TextScaleFactor, row.XamlRoot.Size.Width - 48);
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
        RestoreDefault.Visibility = preferences.Bindings[action].Modified && Owner(action.DefaultChord) == null
            ? Visibility.Visible : Visibility.Collapsed;
        DefaultFeedback();
    }

    internal void Show()
    {
        anchor.MarkEditing(true);
        flyout.ShowAt(anchor);
    }

    internal void Hide() => flyout.Hide();

    ShortcutAction? Owner(KeyChord chord) => preferences.Bindings[chord] is { } owner && owner != action ? owner : null;

    void DefaultFeedback()
    {
        if (Owner(action.DefaultChord) is { } owner) Explain("Default used by", owner);
        else Explain($"Default: {ShortcutText.Chord(action.DefaultChord)}");
    }

    void Explain(string message, ShortcutAction? owner = null)
    {
        conflict = owner;
        OwnerLink.Visibility = owner == null ? Visibility.Collapsed : Visibility.Visible;
        OwnerName.Text = owner == null ? "" : owner.Label.Name;
        Grid.SetColumnSpan(Feedback, owner == null ? 2 : 1);
        Feedback.Text = message;
        string detail = owner == null ? message : $"{message} {OwnerName.Text}";
        AutomationProperties.SetHelpText(RecorderField, detail);
        if (IsLoaded) FrameworkElementAutomationPeer.CreatePeerForElement(RecorderField)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, detail, "ShortcutFeedback");
    }

    void Record(object sender, KeyRoutedEventArgs e)
    {
        var press = new KeyGesture((ushort)e.OriginalKey, WindowShortcutHook.Modifiers(), e.KeyStatus.WasKeyDown);
        var modifiers = press.ChordModifiers;
        if (e.Key == VirtualKey.Tab && modifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            // Restore the draft before WinUI picks the next focusable control for Shift+Tab.
            EndPreview(sender, e);
            return;
        }
        e.Handled = true;
        var capture = press.Capture(out var candidate);
        if (capture == ShortcutCapture.Ignore || (ushort)e.Key == 0xE5)
        {
            // AltGr can first arrive as a synthetic left Ctrl. Don't leave its preview on screen.
            if (!press.IsRepeat) EndPreview(sender, e);
            return;
        }
        if (modifiers == KeyModifiers.None && e.Key == VirtualKey.Escape) { Hide(); return; }
        if (modifiers == KeyModifiers.None && e.Key == VirtualKey.Enter) { Accept(); return; }

        previewing = capture == ShortcutCapture.Modifier;
        SetShortcut.IsEnabled = false;
        if (previewing)
        {
            ShowModifiers(modifiers);
            Explain("Press a key with the modifiers.");
            return;
        }

        draft = null;
        if (capture != ShortcutCapture.Chord)
        {
            Preview.Text = "Press a shortcut…";
            Explain(capture == ShortcutCapture.Unsupported ? "Unsupported key." : "Use Ctrl, Alt or Win, or a function key (F1–F24).");
            return;
        }
        Propose(candidate);
    }

    void ShowModifiers(KeyModifiers modifiers) =>
        Preview.Text = string.Join(" + ", ShortcutText.Modifiers(modifiers)) + " + …";

    void Release(object sender, KeyRoutedEventArgs e)
    {
        if (!previewing) return;
        var remaining = new KeyGesture((ushort)e.OriginalKey, WindowShortcutHook.Modifiers(), false);
        if (remaining.Modifiers == RawKeyModifiers.None) EndPreview(sender, e);
        else ShowModifiers(remaining.ChordModifiers);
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
        SetShortcut.IsEnabled = false;
        draft = candidate;
        if (Owner(candidate) is { } owner) Explain("Already used by", owner);
        else if (preferences.Bindings[action].Chord == candidate) Explain("This is the current shortcut.");
        else
        {
            SetShortcut.IsEnabled = true;
            if (candidate.Modifiers.HasFlag(KeyModifiers.Win)) Explain("Windows may intercept this shortcut.");
            else if ((candidate.Modifiers & ~KeyModifiers.Shift) == KeyModifiers.Ctrl && candidate.Key == ShortcutKey.C)
                Explain("The terminal may not receive copy or interrupt.");
            else if ((candidate.Modifiers & ~KeyModifiers.Shift) == KeyModifiers.Ctrl && candidate.Key == ShortcutKey.V)
                Explain("The terminal may not receive paste.");
            else Explain("Press Enter to set this shortcut.");
        }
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
        if (chord is { } candidate && preferences.Bindings[candidate] != null)
        {
            Propose(candidate);
            return;
        }
        preferences.Set(action, chord);
        Acknowledgment = chord == null ? "Shortcut unassigned" : chord == action.DefaultChord ? "Default restored" : "Shortcut updated";
        Hide();
    }
}
