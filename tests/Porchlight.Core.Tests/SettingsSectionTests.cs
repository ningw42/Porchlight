using System.Collections.Immutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Tomlyn;
using Tomlyn.Model;

namespace Porchlight.Core.Tests;

[TestClass]
public class SettingsSectionTests
{
    static TomlTable ParseTable(string toml) => Toml.ToModel(toml);

    [TestMethod]
    public void AppearanceSectionDecodesDefaultsValidValuesAndRejectsInvalidOnes()
    {
        var defaults = AppearanceSettings.Section.Defaults;
        Assert.AreEqual("appearance", AppearanceSettings.Section.Name);
        Assert.AreEqual(ColorMode.System, defaults.Mode);
        Assert.AreEqual("Catppuccin Latte", defaults.Light);
        Assert.AreEqual("Catppuccin Mocha", defaults.Dark);
        Assert.IsFalse(defaults.TintApp);

        var parsed = AppearanceSettings.Section.Decode(ParseTable("""
            mode = "Dark"
            light = "Catppuccin Latte"
            dark = "Catppuccin Macchiato"
            tint_app = true
            extra_unknown = 42
            """));
        Assert.AreEqual(ColorMode.Dark, parsed.Mode);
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

        Assert.ThrowsExactly<FormatException>(() =>
            AppearanceSettings.Section.Encode(defaults with { Dark = "Unknown" }));
        Assert.ThrowsExactly<FormatException>(() =>
            AppearanceSettings.Section.Encode(defaults with { Mode = (ColorMode)99 }));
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

        var decoded = TerminalSettings.Section.Decode(ParseTable("""
            font_families = ['Family, One', 'Has "quotes"', 'With  spaces', 'Segoe UI Emoji']
            font_size = 12.3
            cursor_shape = "Underscore"
            cursor_blink = false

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
        Assert.AreEqual(0u, decoded.FontFeatures["ss01"]);
        Assert.AreEqual(3u, decoded.FontFeatures["cv11"]);
        Assert.AreEqual(65535u, decoded.FontFeatures["zero"]);

        // Whole font sizes serialize as TOML integers (14, not 14.0); fractional sizes serialize cleanly (12.3, 13.5).
        var wholeDoc = new TomlTable { ["terminal"] = TerminalSettings.Section.Encode(defaults with { FontSize = 14.0m }) };
        StringAssert.Contains(Toml.FromModel(wholeDoc), "font_size = 14");
        Assert.IsFalse(Toml.FromModel(wholeDoc).Contains("14.0", StringComparison.Ordinal));

        var fractionalDoc = new TomlTable { ["terminal"] = TerminalSettings.Section.Encode(defaults with { FontSize = 12.3m }) };
        var fractionalToml = Toml.FromModel(fractionalDoc);
        StringAssert.Contains(fractionalToml, "font_size = 12.3");
        Assert.IsFalse(fractionalToml.Contains("12.3000", StringComparison.Ordinal));

        // Empty font_families array normalizes to null.
        var emptyFamilies = TerminalSettings.Section.Decode(ParseTable("font_families = []"));
        Assert.IsNull(emptyFamilies.FontFamilies);

        // Tri-state cursor_blink distinguishes omitted (null), false, and true.
        Assert.IsNull(TerminalSettings.Section.Decode(ParseTable("")).CursorBlink);
        Assert.IsFalse(TerminalSettings.Section.Decode(ParseTable("cursor_blink = false")).CursorBlink);
        Assert.IsTrue(TerminalSettings.Section.Decode(ParseTable("cursor_blink = true")).CursorBlink);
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

        var defaults = TerminalSettings.Section.Defaults;
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with { FontSize = 0m }));
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with { FontSize = 128.5m }));
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with { FontFamilies = ["Consolas", "CONSOLAS"] }));
        Assert.ThrowsExactly<FormatException>(() => TerminalSettings.Section.Encode(defaults with {
            FontFeatures = TerminalSettings.EmptyFeatures.Add("ss01", 70000u)
        }));
    }

    [TestMethod]
    public void TerminalSettingsImplementsValueEqualityAcrossImmutableCollections()
    {
        var a = new TerminalSettings {
            FontFamilies = ["Cascadia Code", "Segoe UI Emoji"],
            FontSize = 13.5m,
            FontFeatures = TerminalSettings.EmptyFeatures.Add("ss01", 0u).Add("cv11", 3u),
            CursorShape = CursorShape.Bar,
            CursorBlink = true
        };
        var b = new TerminalSettings {
            FontFamilies = ["Cascadia Code", "Segoe UI Emoji"],
            FontSize = 13.50m,
            FontFeatures = TerminalSettings.EmptyFeatures.Add("cv11", 3u).Add("ss01", 0u),
            CursorShape = CursorShape.Bar,
            CursorBlink = true
        };
        Assert.AreEqual(a, b);
        Assert.AreEqual(a.GetHashCode(), b.GetHashCode());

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
