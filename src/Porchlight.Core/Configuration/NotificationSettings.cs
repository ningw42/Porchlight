using Tomlyn.Model;

namespace Porchlight.Core.Configuration;

public static class NotificationSettings
{
    public static SettingsSection<NotificationOptions> Section { get; } = new("notifications", Decode, Encode);

    static NotificationOptions Decode(TomlTable table)
    {
        var defaults = NotificationOptions.Default;
        return new(
            Enabled(table, "notifications", defaults.Enabled),
            Rule("needs_input", defaults.NeedsInput),
            Rule("done", defaults.Done));

        NotificationKindRule Rule(string key, NotificationKindRule fallback)
        {
            if (!table.TryGetValue(key, out var raw)) return fallback;
            string path = $"notifications.{key}";
            if (raw is not TomlTable rule) throw new FormatException($"{path} must be a table.");
            var sound = fallback.Sound;
            if (rule.TryGetValue("sound", out var value) &&
                (value is not string name || !Enum.TryParse(name, out sound) || Enum.GetName(sound) != name))
                throw new FormatException($"{path}.sound must be None, Default, IM, Mail, Reminder, or SMS.");
            return new(Enabled(rule, path, fallback.Enabled), sound);
        }
    }

    static bool Enabled(TomlTable table, string path, bool fallback) =>
        !table.TryGetValue("enabled", out var raw) ? fallback :
        raw is bool enabled ? enabled : throw new FormatException($"{path}.enabled must be a boolean.");

    static TomlTable Encode(NotificationOptions options) => new() {
        ["enabled"] = options.Enabled,
        ["needs_input"] = EncodeRule("needs_input", options.NeedsInput),
        ["done"] = EncodeRule("done", options.Done)
    };

    static TomlTable EncodeRule(string key, NotificationKindRule rule)
    {
        if (!Enum.IsDefined(rule.Sound)) throw new FormatException($"Invalid notifications.{key}.sound.");
        return new() { ["enabled"] = rule.Enabled, ["sound"] = rule.Sound.ToString() };
    }
}
