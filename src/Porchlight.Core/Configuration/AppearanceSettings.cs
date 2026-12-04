using Tomlyn.Model;

namespace Porchlight.Core.Configuration;

public enum ColorMode
{
    System,
    Light,
    Dark
}

public enum WindowBackdrop
{
    Mica,
    MicaAlt,
    Acrylic,
    None
}

public sealed record AppearanceSettings
{
    public ColorMode Mode { get; init; } = ColorMode.System;
    public WindowBackdrop Backdrop { get; init; } = WindowBackdrop.MicaAlt;
    public string Light { get; init; } = BuiltInTerminalSchemes.Latte.Name;
    public string Dark { get; init; } = BuiltInTerminalSchemes.Mocha.Name;
    public bool TintApp { get; init; }

    public static SettingsSection<AppearanceSettings> Section { get; } = new("appearance", Decode, Encode);

    public static bool TryParseMode(string? text, out ColorMode mode)
    {
        switch (text)
        {
            case "System": mode = ColorMode.System; return true;
            case "Light": mode = ColorMode.Light; return true;
            case "Dark": mode = ColorMode.Dark; return true;
            default: mode = default; return false;
        }
    }

    public static bool TryParseBackdrop(string? text, out WindowBackdrop backdrop)
    {
        switch (text)
        {
            case "Mica": backdrop = WindowBackdrop.Mica; return true;
            case "MicaAlt": backdrop = WindowBackdrop.MicaAlt; return true;
            case "Acrylic": backdrop = WindowBackdrop.Acrylic; return true;
            case "None": backdrop = WindowBackdrop.None; return true;
            default: backdrop = default; return false;
        }
    }

    static AppearanceSettings Decode(TomlTable table)
    {
        var mode = ColorMode.System;
        if (table.TryGetValue("mode", out var rawMode))
        {
            if (rawMode is not string modeText || !TryParseMode(modeText, out mode))
                throw new FormatException("appearance.mode must be \"System\", \"Light\", or \"Dark\".");
        }

        var backdrop = WindowBackdrop.MicaAlt;
        if (table.TryGetValue("backdrop", out var rawBackdrop))
        {
            if (rawBackdrop is not string backdropText || !TryParseBackdrop(backdropText, out backdrop))
                throw new FormatException("appearance.backdrop must be \"Mica\", \"MicaAlt\", \"Acrylic\", or \"None\".");
        }

        var light = BuiltInTerminalSchemes.Latte.Name;
        if (table.TryGetValue("light", out var rawLight))
        {
            if (rawLight is not string name || !HasScheme(BuiltInTerminalSchemes.Light, name))
                throw new FormatException("appearance.light must name a built-in light color scheme.");
            light = name;
        }

        var dark = BuiltInTerminalSchemes.Mocha.Name;
        if (table.TryGetValue("dark", out var rawDark))
        {
            if (rawDark is not string name || !HasScheme(BuiltInTerminalSchemes.Dark, name))
                throw new FormatException("appearance.dark must name a built-in dark color scheme.");
            dark = name;
        }

        bool tintApp = false;
        if (table.TryGetValue("tint_app", out var rawTint))
        {
            if (rawTint is not bool b)
                throw new FormatException("appearance.tint_app must be a boolean.");
            tintApp = b;
        }

        return new() { Mode = mode, Backdrop = backdrop, Light = light, Dark = dark, TintApp = tintApp };
    }

    static TomlTable Encode(AppearanceSettings value)
    {
        if (!Enum.IsDefined(value.Mode))
            throw new FormatException("appearance.mode must be \"System\", \"Light\", or \"Dark\".");
        if (!Enum.IsDefined(value.Backdrop))
            throw new FormatException("appearance.backdrop must be \"Mica\", \"MicaAlt\", \"Acrylic\", or \"None\".");
        if (string.IsNullOrEmpty(value.Light) || !HasScheme(BuiltInTerminalSchemes.Light, value.Light))
            throw new FormatException("appearance.light must name a built-in light color scheme.");
        if (string.IsNullOrEmpty(value.Dark) || !HasScheme(BuiltInTerminalSchemes.Dark, value.Dark))
            throw new FormatException("appearance.dark must name a built-in dark color scheme.");

        return new TomlTable {
            ["mode"] = value.Mode.ToString(),
            ["backdrop"] = value.Backdrop.ToString(),
            ["light"] = value.Light,
            ["dark"] = value.Dark,
            ["tint_app"] = value.TintApp
        };
    }

    static bool HasScheme(IReadOnlyList<TerminalScheme> catalog, string name) =>
        catalog.Any(s => string.Equals(s.Name, name, StringComparison.Ordinal));
}
