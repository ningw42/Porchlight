using System.Collections.Immutable;
using Tomlyn.Model;
using Tomlyn.Syntax;

namespace Porchlight.Core.Configuration;

public sealed record ShortcutSettings
{
    public static SettingsSection<ShortcutSettings> Section { get; } = CreateSection(ShortcutActions.All);
    public static ShortcutSettings Defaults => Section.Defaults;

    internal ShortcutSettings(ImmutableArray<ShortcutAction> actions) => Actions = actions;
    internal ImmutableArray<ShortcutAction> Actions { get; }
    // Retain a hand-written empty string so reset can remove it from the CST.
    readonly record struct Entry(KeyChord? Chord, bool Inherit = false);
    ImmutableDictionary<ShortcutAction, Entry> Entries { get; init; } = ImmutableDictionary<ShortcutAction, Entry>.Empty;

    internal ShortcutSettings Bind(ShortcutAction action, KeyChord? chord)
    {
        if (!Actions.Contains(action)) throw new ArgumentException("Unknown shortcut action.", nameof(action));
        return this with { Entries = Entries.SetItem(action, new(chord)) };
    }

    internal ShortcutSettings Reset(ShortcutAction action) => this with { Entries = Entries.Remove(action) };

    internal bool Overrides(ShortcutAction action) => Entries.TryGetValue(action, out var entry) && !entry.Inherit;
    internal IEnumerable<(ShortcutAction Action, KeyChord Chord)> Bindings
    {
        get
        {
            foreach (var (action, entry) in Entries)
                if (entry.Chord is { } chord) yield return (action, chord);
        }
    }

    internal static SettingsSection<ShortcutSettings> CreateSection(ImmutableArray<ShortcutAction> actions) =>
        new("shortcuts", table => Decode(actions, table), Encode) {
            ValidateSyntax = (document, table) =>
            {
                var section = document.Tables.OfType<TableSyntax>().FirstOrDefault(t =>
                    t.Name?.Key is BareKeySyntax { Key.Text: "shortcuts" } && t.Name.DotKeys.ChildrenCount == 0);
                foreach (var action in actions)
                {
                    if (table.ContainsKey(action.Id) && section?.Items.Any(item =>
                        item.Key?.Key is BareKeySyntax bare && bare.Key?.Text == action.Id && item.Key.DotKeys.ChildrenCount == 0) != true)
                        throw new FormatException($"shortcuts.{action.Id} must be an unquoted key directly under [shortcuts].");
                }
                // The first edit would otherwise reuse the unsupported container.
                if (section == null) throw new FormatException("Use a bare [shortcuts] table header.");
            }
        };

    static ShortcutSettings Decode(ImmutableArray<ShortcutAction> actions, TomlTable table)
    {
        var entries = ImmutableDictionary.CreateBuilder<ShortcutAction, Entry>();
        var claimed = new HashSet<KeyChord>();
        foreach (var (key, value) in table)
        {
            if (value is TomlTable or TomlTableArray) throw new FormatException($"shortcuts.{key} cannot be a table.");
            var action = actions.FirstOrDefault(a => a.Id == key);
            if (action == null) continue;
            if (value is not string text) throw new FormatException($"shortcuts.{key} must be a string.");
            if (text == "" || text.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(action, new(null, Inherit: text == ""));
                continue;
            }
            if (!KeyChord.TryParse(text, out var chord))
                throw new FormatException($"shortcuts.{key} must be a valid chord, an empty string or 'none'.");
            if (!claimed.Add(chord)) throw new FormatException($"shortcuts.{key} duplicates the chord {chord}.");
            entries.Add(action, new(chord));
        }
        return new(actions) { Entries = entries.ToImmutable() };
    }

    static TomlTable Encode(ShortcutSettings settings)
    {
        var table = new TomlTable();
        foreach (var (action, entry) in settings.Entries)
            table[action.Id] = entry.Inherit ? "" : entry.Chord?.ToString() ?? "none";
        return table;
    }
}
