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

internal sealed class AppearancePreferences(SettingsCoordinator coordinator, Action appearanceChanged)
{
    public SchemeChoices Light { get; } = new(
        coordinator.LightSchemeNames,
        () => coordinator.SelectedLightIndex,
        coordinator.SelectLightScheme,
        appearanceChanged);

    public SchemeChoices Dark { get; } = new(
        coordinator.DarkSchemeNames,
        () => coordinator.SelectedDarkIndex,
        coordinator.SelectDarkScheme,
        appearanceChanged);

    public string Mode
    {
        get => coordinator.Mode.ToString();
        set
        {
            if (!AppearanceSettings.TryParseMode(value, out var parsed) || parsed == coordinator.Mode) return;
            coordinator.SetColorMode(parsed);
            appearanceChanged();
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
