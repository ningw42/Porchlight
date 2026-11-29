using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Porchlight.App;

public sealed partial class AppearanceSettingsPage : Page
{
    AppearancePreferences Preferences { get; set; } = null!;

    public AppearanceSettingsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e) => Preferences = (AppearancePreferences)e.Parameter;
}
