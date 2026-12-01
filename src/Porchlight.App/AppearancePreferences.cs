using Porchlight.Core.Configuration;

namespace Porchlight.App;

// Thin XAML binding facade over SettingsCoordinator. Opening Settings or TwoWay binding
// initialization with the unchanged value never invokes SettingsStore.Edit.
internal sealed class SchemeChoices(string[] names, Func<int> getIndex, Action<int> setIndex, Action changed)
{
    public string[] Names { get; } = names;
    public int SelectedIndex
    {
        get => getIndex();
        set
        {
            if (value < 0 || value >= Names.Length || value == getIndex()) return;
            setIndex(value);
            changed();
        }
    }
}

internal sealed class AppearancePreferences(SettingsCoordinator coordinator, Action schemeChanged)
{
    public SchemeChoices Light { get; } = new(
        coordinator.LightSchemeNames,
        () => coordinator.SelectedLightIndex,
        coordinator.SelectLightScheme,
        schemeChanged);

    public SchemeChoices Dark { get; } = new(
        coordinator.DarkSchemeNames,
        () => coordinator.SelectedDarkIndex,
        coordinator.SelectDarkScheme,
        schemeChanged);

    public string Mode
    {
        get => coordinator.Mode.ToString();
        set
        {
            var next = value switch {
                "System" => ColorMode.System,
                "Light" => ColorMode.Light,
                "Dark" => ColorMode.Dark,
                _ => (ColorMode?)null
            };
            if (next is not { } parsed || parsed == coordinator.Mode) return;
            coordinator.SetColorMode(parsed);
            schemeChanged();
        }
    }

    public bool TintApp
    {
        get => coordinator.TintApp;
        set
        {
            if (value == coordinator.TintApp) return;
            // Preference only; never triggers a terminal renderer palette reload.
            coordinator.SetTintApp(value);
        }
    }
}
