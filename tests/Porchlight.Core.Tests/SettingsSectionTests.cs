using System.Collections.Immutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Tomlyn;
using Tomlyn.Model;

namespace Porchlight.Core.Tests;

[TestClass]
public class SettingsSectionTests
{
    static TomlTable ParseTable(string toml) => TomlSerializer.Deserialize<TomlTable>(toml)!;

    [TestMethod]
    public void AppearanceSectionDecodesDefaultsValidValuesAndRejectsInvalidOnes()
    {
        var defaults = AppearanceSettings.Section.Defaults;
        Assert.AreEqual("appearance", AppearanceSettings.Section.Name);
        Assert.AreEqual(ColorMode.System, defaults.Mode);
        Assert.AreEqual(WindowBackdrop.MicaAlt, defaults.Backdrop);
        Assert.AreEqual("Catppuccin Latte", defaults.Light);
        Assert.AreEqual("Catppuccin Mocha", defaults.Dark);
        Assert.IsFalse(defaults.TintApp);

        Assert.IsTrue(AppearanceSettings.TryParseBackdrop("Mica", out var parsedMica));
        Assert.AreEqual(WindowBackdrop.Mica, parsedMica);
        Assert.IsTrue(AppearanceSettings.TryParseBackdrop("MicaAlt", out var parsedMicaAlt));
        Assert.AreEqual(WindowBackdrop.MicaAlt, parsedMicaAlt);
        Assert.IsTrue(AppearanceSettings.TryParseBackdrop("Acrylic", out var parsedAcrylic));
        Assert.AreEqual(WindowBackdrop.Acrylic, parsedAcrylic);
        Assert.IsTrue(AppearanceSettings.TryParseBackdrop("None", out var parsedNone));
        Assert.AreEqual(WindowBackdrop.None, parsedNone);
        foreach (var badText in new[] { null, "", "mica", "MICAALT", "Mica Alt", "acrylic", "none", "Base", "0", "1" })
            Assert.IsFalse(AppearanceSettings.TryParseBackdrop(badText, out _), badText ?? "<null>");

        Assert.AreEqual(WindowBackdrop.MicaAlt, AppearanceSettings.Section.Decode(ParseTable("")).Backdrop);

        foreach (var (backdrop, expectedToml) in new[] {
            (WindowBackdrop.Mica, "Mica"),
            (WindowBackdrop.MicaAlt, "MicaAlt"),
            (WindowBackdrop.Acrylic, "Acrylic"),
            (WindowBackdrop.None, "None")
        })
        {
            var encodedBackdrop = AppearanceSettings.Section.Encode(defaults with { Backdrop = backdrop });
            Assert.AreEqual(expectedToml, encodedBackdrop["backdrop"]);
            Assert.AreEqual(backdrop, AppearanceSettings.Section.Decode(encodedBackdrop).Backdrop);
        }

        var parsed = AppearanceSettings.Section.Decode(ParseTable("""
            mode = "Dark"
            backdrop = "Acrylic"
            light = "Catppuccin Latte"
            dark = "Catppuccin Macchiato"
            tint_app = true
            extra_unknown = 42
            """));
        Assert.AreEqual(ColorMode.Dark, parsed.Mode);
        Assert.AreEqual(WindowBackdrop.Acrylic, parsed.Backdrop);
        Assert.AreEqual("Catppuccin Latte", parsed.Light);
        Assert.AreEqual("Catppuccin Macchiato", parsed.Dark);
        Assert.IsTrue(parsed.TintApp);

        var encoded = AppearanceSettings.Section.Encode(parsed);
        Assert.AreEqual(parsed, AppearanceSettings.Section.Decode(encoded));

        foreach (var bad in new[] {
            """mode = "Sepia" """,
            "mode = 1",
            """light = "Catppuccin Mocha" """,
            """dark = "Catppuccin Latte" """,
            """dark = "Not A Scheme" """,
            "light = false",
            """tint_app = "yes" """
        })
        {
            Assert.ThrowsExactly<FormatException>(() => AppearanceSettings.Section.Decode(ParseTable(bad)), bad);
        }

        foreach (var badBackdrop in new[] {
            """backdrop = "mica" """,
            """backdrop = "MICAALT" """,
            """backdrop = "Mica Alt" """,
            """backdrop = "Blur" """,
            """backdrop = "" """,
            "backdrop = 0",
            "backdrop = true"
        })
        {
            var ex = Assert.ThrowsExactly<FormatException>(() => AppearanceSettings.Section.Decode(ParseTable(badBackdrop)), badBackdrop);
            StringAssert.Contains(ex.Message, "appearance.backdrop");
        }

        Assert.ThrowsExactly<FormatException>(() =>
            AppearanceSettings.Section.Encode(defaults with { Dark = "Unknown" }));
        Assert.ThrowsExactly<FormatException>(() =>
            AppearanceSettings.Section.Encode(defaults with { Mode = (ColorMode)99 }));
        var encodeBackdropEx = Assert.ThrowsExactly<FormatException>(() =>
            AppearanceSettings.Section.Encode(defaults with { Backdrop = (WindowBackdrop)99 }));
        StringAssert.Contains(encodeBackdropEx.Message, "appearance.backdrop");
    }

    [TestMethod]
    public void TerminalSectionRoundTripsFontsFractionalSizeUintFeaturesAndTriStateBlink()
    {
        var defaults = TerminalSettings.Section.Defaults;
        Assert.AreEqual("terminal", TerminalSettings.Section.Name);
        Assert.IsNull(defaults.FontFamilies);
        Assert.IsNull(defaults.FontSize);
        Assert.IsEmpty(defaults.FontFeatures);
        Assert.AreEqual(CursorShape.Vintage, defaults.CursorShape);
        Assert.IsNull(defaults.CursorBlink);
        Assert.AreEqual(ScrollbarVisibility.Visible, defaults.ScrollbarVisibility);
        Assert.AreEqual(IntenseTextStyle.Bright, defaults.IntenseTextStyle);

        Assert.IsTrue(TerminalSettings.TryParseScrollbarVisibility("Visible", out var parsedVisible));
        Assert.AreEqual(ScrollbarVisibility.Visible, parsedVisible);
        Assert.IsTrue(TerminalSettings.TryParseScrollbarVisibility("Hidden", out var parsedHidden));
        Assert.AreEqual(ScrollbarVisibility.Hidden, parsedHidden);
        Assert.IsTrue(TerminalSettings.TryParseScrollbarVisibility("Always", out var parsedAlways));
        Assert.AreEqual(ScrollbarVisibility.Always, parsedAlways);
        foreach (var badText in new[] { null, "", "visible", "HIDDEN", "Auto", "0", "1" })
            Assert.IsFalse(TerminalSettings.TryParseScrollbarVisibility(badText, out _), badText ?? "<null>");

        foreach (var mode in new[] { ScrollbarVisibility.Visible, ScrollbarVisibility.Hidden, ScrollbarVisibility.Always })
        {
            var encodedMode = TerminalSettings.Section.Encode(defaults with { ScrollbarVisibility = mode });
            Assert.AreEqual(mode, TerminalSettings.Section.Decode(encodedMode).ScrollbarVisibility);
        }

        foreach (var (style, expectedToml) in new[] {
            (IntenseTextStyle.None, "none"),
            (IntenseTextStyle.Bold, "bold"),
            (IntenseTextStyle.Bright, "bright"),
            (IntenseTextStyle.All, "all")
        })
        {
            var encodedStyle = TerminalSettings.Section.Encode(defaults with { IntenseTextStyle = style });
            Assert.AreEqual(expectedToml, encodedStyle["intense_text_style"]);
            Assert.AreEqual(style, TerminalSettings.Section.Decode(encodedStyle).IntenseTextStyle);
        }

        var decoded = TerminalSettings.Section.Decode(ParseTable("""
            font_families = ['Family, One', 'Has "quotes"', 'With  spaces', 'Segoe UI Emoji']
            font_size = 12.3
            cursor_shape = "Underscore"
            cursor_blink = false
            scrollbar_visibility = "Hidden"
            intense_text_style = "all"

            [font_features]
            ss01 = 0
            cv11 = 3
            zero = 65535
            """));
        CollectionAssert.AreEqual(
            new[] { "Family, One", "Has \"quotes\"", "With  spaces", "Segoe UI Emoji" },
            decoded.FontFamilies!.Value.ToArray());
        Assert.AreEqual(12.3m, decoded.FontSize);
        Assert.AreEqual(CursorShape.Underscore, decoded.CursorShape);
        Assert.IsFalse(decoded.CursorBlink);
        Assert.AreEqual(ScrollbarVisibility.Hidden, decoded.ScrollbarVisibility);
        Assert.AreEqual(IntenseTextStyle.All, decoded.IntenseTextStyle);
        Assert.AreEqual(0u, decoded.FontFeatures["ss01"]);
        Assert.AreEqual(3u, decoded.FontFeatures["cv11"]);
        Assert.AreEqual(65535u, decoded.FontFeatures["zero"]);

        // Whole font sizes serialize as TOML integers (14, not 14.0); fractional sizes serialize cleanly (12.3, 13.5).
        var wholeDoc = new TomlTable { ["terminal"] = TerminalSettings.Section.Encode(defaults with { FontSize = 14.0m }) };
        StringAssert.Contains(TomlSerializer.Serialize(wholeDoc), "font_size = 14");
        Assert.IsFalse(TomlSerializer.Serialize(wholeDoc).Contains("14.0", StringComparison.Ordinal));

        var fractionalDoc = new TomlTable { ["terminal"] = TerminalSettings.Section.Encode(defaults with { FontSize = 12.3m }) };
        var fractionalToml = TomlSerializer.Serialize(fractionalDoc);
        StringAssert.Contains(fractionalToml, "font_size = 12.3");
        Assert.IsFalse(fractionalToml.Contains("12.3000", StringComparison.Ordinal));

        // Empty font_families array normalizes to null.
        var emptyFamilies = TerminalSettings.Section.Decode(ParseTable("font_families = []"));
        Assert.IsNull(emptyFamilies.FontFamilies);

        // Tri-state cursor_blink distinguishes omitted (null), false, and true.
        Assert.IsNull(TerminalSettings.Section.Decode(ParseTable("")).CursorBlink);
        Assert.AreEqual(ScrollbarVisibility.Visible, TerminalSettings.Section.Decode(ParseTable("")).ScrollbarVisibility);
        Assert.AreEqual(IntenseTextStyle.Bright, TerminalSettings.Section.Decode(ParseTable("")).IntenseTextStyle);
        Assert.IsFalse(TerminalSettings.Section.Decode(ParseTable("cursor_blink = false")).CursorBlink);
        Assert.IsTrue(TerminalSettings.Section.Decode(ParseTable("cursor_blink = true")).CursorBlink);
    }

    [TestMethod]
    public void CopyOnSelectionDefaultsOffAndRoundTripsAsABoolean()
    {
        var section = TerminalSettings.Section;
        Assert.IsFalse(section.Decode(ParseTable("")).CopyOnSelection);
        foreach (bool enabled in new[] { true, false })
        {
            var settings = section.Decode(ParseTable(enabled ? "copy_on_selection = true" : "copy_on_selection = false"));
            Assert.AreEqual(enabled, settings.CopyOnSelection);
            Assert.AreEqual(enabled, section.Encode(settings)["copy_on_selection"]);
        }
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow("allow_osc52_clipboard_write = true", true)]
    [DataRow("allow_osc52_clipboard_write = false", false)]
    public void Osc52ClipboardWriteDefaultsOffAndRoundTripsAsABoolean(string toml, bool expected)
    {
        var section = TerminalSettings.Section;
        var settings = section.Decode(ParseTable(toml));
        Assert.AreEqual(expected, settings.AllowOsc52ClipboardWrite);
        Assert.AreEqual(expected, section.Encode(settings)["allow_osc52_clipboard_write"]);
    }

    [TestMethod]
    [DataRow("copy_on_selection", "\"true\"")]
    [DataRow("copy_on_selection", "1")]
    [DataRow("allow_osc52_clipboard_write", "\"true\"")]
    [DataRow("allow_osc52_clipboard_write", "1")]
    public void ClipboardSettingsRequireTomlBooleans(string key, string raw)
    {
        var ex = Assert.ThrowsExactly<FormatException>(() =>
            TerminalSettings.Section.Decode(ParseTable($"{key} = {raw}")));
        StringAssert.Contains(ex.Message, $"terminal.{key}");
    }

    [TestMethod]
    public void TerminalSectionRejectsInvalidFamiliesSizesShapesBlinkAndFeatures()
    {
        foreach (var bad in new[] {
            """font_families = "Consolas" """,
            "font_families = [123]",
            """font_families = [""]""",
            """font_families = ["   "]""",
            """font_families = ["Consolas", "consolas"]""",
            "font_size = 0",
            "font_size = -12",
            "font_size = 128.1",
            "font_size = nan",
            "font_size = inf",
            """font_size = "14" """,
            """cursor_shape = "Block" """,
            "cursor_shape = 2",
            """cursor_blink = "true" """,
            """font_features = "ss01" """,
            "[font_features]\nshort = 1",
            "[font_features]\nss01 = 1.0",
            "[font_features]\nss01 = 1.5",
            "[font_features]\nss01 = -1",
            "[font_features]\nss01 = 65536",
            "[font_features]\nss01 = true",
            "[font_features]\n\"a\\tb \" = 1"
        })
        {
            Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Decode(ParseTable(bad)), bad);
        }

        foreach (var badScrollbar in new[] {
            """scrollbar_visibility = "visible" """,
            """scrollbar_visibility = "HIDDEN" """,
            """scrollbar_visibility = "Auto" """,
            """scrollbar_visibility = "0" """,
            "scrollbar_visibility = 0",
            "scrollbar_visibility = true"
        })
        {
            var ex = Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Decode(ParseTable(badScrollbar)), badScrollbar);
            StringAssert.Contains(ex.Message, "terminal.scrollbar_visibility");
        }

        foreach (var badIntense in new[] {
            """intense_text_style = "Bright" """,
            """intense_text_style = "ALL" """,
            """intense_text_style = "Both" """,
            """intense_text_style = "Bold font" """,
            """intense_text_style = "" """,
            """intense_text_style = "bright_bold" """,
            "intense_text_style = 0",
            "intense_text_style = true"
        })
        {
            var ex = Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Decode(ParseTable(badIntense)), badIntense);
            StringAssert.Contains(ex.Message, "terminal.intense_text_style");
            foreach (var literal in new[] { "\"none\"", "\"bold\"", "\"bright\"", "\"all\"" })
                StringAssert.Contains(ex.Message, literal);
        }

        var defaults = TerminalSettings.Section.Defaults;
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with { FontSize = 0m }));
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with { FontSize = 128.5m }));
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with { FontFamilies = ["Consolas", "CONSOLAS"] }));
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with {
            FontFeatures = TerminalSettings.EmptyFeatures.Add("ss01", 70000u)
        }));
        var encodeEx = Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with {
            ScrollbarVisibility = (ScrollbarVisibility)99
        }));
        StringAssert.Contains(encodeEx.Message, "terminal.scrollbar_visibility");
        var encodeIntenseEx = Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with {
            IntenseTextStyle = (IntenseTextStyle)99
        }));
        StringAssert.Contains(encodeIntenseEx.Message, "terminal.intense_text_style");
        foreach (var literal in new[] { "\"none\"", "\"bold\"", "\"bright\"", "\"all\"" })
            StringAssert.Contains(encodeIntenseEx.Message, literal);
    }

    [TestMethod]
    public void TerminalSettingsImplementsValueEqualityAcrossImmutableCollections()
    {
        var a = new TerminalSettings {
            FontFamilies = ["Cascadia Code", "Segoe UI Emoji"],
            FontSize = 13.5m,
            FontFeatures = TerminalSettings.EmptyFeatures.Add("ss01", 0u).Add("cv11", 3u),
            CursorShape = CursorShape.Bar,
            CursorBlink = true,
            ScrollbarVisibility = ScrollbarVisibility.Always,
            IntenseTextStyle = IntenseTextStyle.All
        };
        var b = new TerminalSettings {
            FontFamilies = ["Cascadia Code", "Segoe UI Emoji"],
            FontSize = 13.50m,
            FontFeatures = TerminalSettings.EmptyFeatures.Add("cv11", 3u).Add("ss01", 0u),
            CursorShape = CursorShape.Bar,
            CursorBlink = true,
            ScrollbarVisibility = ScrollbarVisibility.Always,
            IntenseTextStyle = IntenseTextStyle.All
        };
        Assert.AreEqual(a, b);
        Assert.AreEqual(a.GetHashCode(), b.GetHashCode());

        // ScrollbarVisibility participates in equality and hashing.
        var differentScrollbar = a with { ScrollbarVisibility = ScrollbarVisibility.Hidden };
        Assert.AreNotEqual(a, differentScrollbar);
        Assert.AreNotEqual(a.GetHashCode(), differentScrollbar.GetHashCode());

        // IntenseTextStyle participates in equality and hashing.
        var differentIntense = a with { IntenseTextStyle = IntenseTextStyle.Bold };
        Assert.AreNotEqual(a, differentIntense);
        Assert.AreNotEqual(a.GetHashCode(), differentIntense.GetHashCode());

        var copyOnSelection = a with { CopyOnSelection = true };
        Assert.AreNotEqual(a, copyOnSelection);
        Assert.AreNotEqual(a.GetHashCode(), copyOnSelection.GetHashCode());

        var allowClipboardWrite = a with { AllowOsc52ClipboardWrite = true };
        Assert.AreNotEqual(a, allowClipboardWrite);
        Assert.AreNotEqual(a.GetHashCode(), allowClipboardWrite.GetHashCode());

        // Order matters for FontFamilies.
        var reordered = a with { FontFamilies = ["Segoe UI Emoji", "Cascadia Code"] };
        Assert.AreNotEqual(a, reordered);

        // Absent vs explicit zero differs for FontFeatures.
        var missingFeature = a with { FontFeatures = TerminalSettings.EmptyFeatures.Add("cv11", 3u) };
        Assert.AreNotEqual(a, missingFeature);

        // Empty ImmutableArray normalizes to null.
        var emptyArray = new TerminalSettings { FontFamilies = ImmutableArray<string>.Empty };
        Assert.AreEqual(new TerminalSettings(), emptyArray);
        Assert.IsNull(emptyArray.FontFamilies);
    }
}
