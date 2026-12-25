using System.Collections.Immutable;
using Tomlyn.Model;

namespace Porchlight.Core.Configuration;

public sealed record ShortcutSettings
{
    public static SettingsSection<ShortcutSettings> Section { get; } = CreateSection(ShortcutActions.All);
    public static ShortcutSettings Defaults => Section.Defaults;

    internal ShortcutSettings(ImmutableArray<ShortcutAction> actions) => Actions = actions;
    internal ImmutableArray<ShortcutAction> Actions { get; }
    // Absence inherits; a present null explicitly frees the chord.
    internal ImmutableDictionary<ShortcutAction, KeyChord?> Overrides { get; init; } = ImmutableDictionary<ShortcutAction, KeyChord?>.Empty;

    internal static SettingsSection<ShortcutSettings> CreateSection(ImmutableArray<ShortcutAction> actions) =>
        new("shortcuts", table => Decode(actions, table), Encode);

    static ShortcutSettings Decode(ImmutableArray<ShortcutAction> actions, TomlTable table)
    {
        var overrides = ImmutableDictionary.CreateBuilder<ShortcutAction, KeyChord?>();
        var claimed = new HashSet<KeyChord>();
        foreach (var (key, value) in table)
        {
            if (value is TomlTable or TomlTableArray) throw new FormatException($"shortcuts.{key} cannot be a table.");
            var action = actions.FirstOrDefault(a => a.Id == key);
            if (action == null || value is "") continue;
            if (value is not string text) throw new FormatException($"shortcuts.{key} must be a string.");
            if (text.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                overrides.Add(action, null);
                continue;
            }
            if (!KeyChord.TryParse(text, out var chord))
                throw new FormatException($"shortcuts.{key} must be a valid chord, an empty string or 'none'.");
            if (!claimed.Add(chord)) throw new FormatException($"shortcuts.{key} duplicates the chord {chord}.");
            overrides.Add(action, chord);
        }
        return new(actions) { Overrides = overrides.ToImmutable() };
    }

    static TomlTable Encode(ShortcutSettings settings)
    {
        var table = new TomlTable();
        foreach (var (action, chord) in settings.Overrides)
            table[action.Id] = chord?.ToString() ?? "none";
        return table;
    }
}
