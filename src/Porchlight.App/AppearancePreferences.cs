using Microsoft.UI.Xaml;
using Porchlight.Core.Configuration;

namespace Porchlight.App;

// Run-local choices. An explicit launch import starts selected for both modes,
// even if its name also occurs in the built-in catalog.
internal sealed class SchemeChoices
{
    readonly TerminalScheme[] schemes;
    readonly Action changed;
    int selected;
    public string[] Names { get; }
    public TerminalScheme Scheme => schemes[selected];
    public int SelectedIndex
    {
        get => selected;
        set
        {
            if (value < 0 || value >= schemes.Length || value == selected) return;
            selected = value;
            changed();
        }
    }

    public SchemeChoices(IReadOnlyList<TerminalScheme> builtIns, TerminalScheme? imported, Action changed)
    {
        this.changed = changed;
        schemes = imported == null ? [.. builtIns] : [.. builtIns, imported];
        Names = schemes.Select(s => s == imported ? $"{s.Name} (imported)" : s.Name).ToArray();
        selected = schemes.Length - 1; // Each list ends with its default, or the launch import when present.
    }
}

internal sealed class AppearancePreferences(TerminalScheme? imported, Action schemeChanged)
{
    public SchemeChoices Light { get; } = new(BuiltInTerminalSchemes.Light, imported, schemeChanged);
    public SchemeChoices Dark { get; } = new(BuiltInTerminalSchemes.Dark, imported, schemeChanged);
    public string Mode
    {
        get;
        set
        {
            if (value is not ("System" or "Light" or "Dark") || value == field) return;
            field = value;
            schemeChanged();
        }
    } = "System";
    public bool TintApp { get; set; } // Preference only; not part of the terminal palette.

    internal TerminalScheme Resolve(ElementTheme systemTheme) => Mode switch
    {
        "Light" => Light.Scheme,
        "Dark" => Dark.Scheme,
        _ => systemTheme == ElementTheme.Light ? Light.Scheme : Dark.Scheme
    };
}
