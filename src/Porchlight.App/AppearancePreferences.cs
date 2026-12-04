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

    public string Backdrop
    {
        get => FormatBackdrop(coordinator.Backdrop);
        set
        {
            if (!TryParseBackdropLabel(value, out var parsed) || !coordinator.SetBackdrop(parsed)) return;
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

    static readonly (WindowBackdrop Value, string Label)[] BackdropLabels =
    [
        (WindowBackdrop.Mica, "Mica"),
        (WindowBackdrop.MicaAlt, "Mica Alt"),
        (WindowBackdrop.Acrylic, "Acrylic"),
        (WindowBackdrop.None, "None")
    ];

    static string FormatBackdrop(WindowBackdrop backdrop)
    {
        foreach (var (value, label) in BackdropLabels)
            if (value == backdrop) return label;
        return "Mica Alt";
    }

    static bool TryParseBackdropLabel(string? text, out WindowBackdrop backdrop)
    {
        foreach (var (value, label) in BackdropLabels)
        {
            if (string.Equals(label, text, StringComparison.Ordinal))
            {
                backdrop = value;
                return true;
            }
        }
        backdrop = default;
        return false;
    }
}
