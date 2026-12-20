using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Porchlight.Core;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class NotificationsSettingsPage : Page
{
    static readonly NotificationSound[] Sounds = [NotificationSound.Default, NotificationSound.Reminder,
        NotificationSound.Mail, NotificationSound.IM, NotificationSound.SMS, NotificationSound.None];

    public NotificationsSettingsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        var preferences = (NotificationPreferences)e.Parameter;
        AgentNotificationsSwitch.IsOn = preferences.Options.Enabled;
        AgentNotificationsSwitch.Toggled += (_, _) => preferences.SetEnabled(AgentNotificationsSwitch.IsOn);
        BindRow(AttentionKind.NeedsInput, NeedsInputSwitch, NeedsInputSound, NeedsInputPreview);
        BindRow(AttentionKind.Done, DoneSwitch, DoneSound, DonePreview);

        void BindRow(AttentionKind kind, ToggleSwitch toggle, ComboBox picker, Button preview)
        {
            // Restore before subscribing: navigating to this page must not write or preview.
            var rule = preferences.Options.For(kind);
            toggle.IsOn = rule.Enabled;
            picker.ItemsSource = Sounds.Select(sound => sound.ToString()).ToArray();
            picker.SelectedIndex = Array.IndexOf(Sounds, rule.Sound);
            UpdateEnabled();

            AgentNotificationsSwitch.Toggled += (_, _) => UpdateEnabled();
            toggle.Toggled += (_, _) =>
            {
                preferences.SetEnabled(kind, toggle.IsOn);
                UpdateEnabled();
            };
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedIndex < 0) return;
                preferences.SetSound(kind, Sounds[picker.SelectedIndex]);
                UpdateEnabled();
            };
            preview.Click += (_, _) => preferences.Preview(kind);

            void UpdateEnabled()
            {
                toggle.IsEnabled = AgentNotificationsSwitch.IsOn;
                picker.IsEnabled = toggle.IsEnabled && toggle.IsOn;
                preview.IsEnabled = picker.IsEnabled && preferences.Options.For(kind).Sound != NotificationSound.None;
            }
        }
    }
}
