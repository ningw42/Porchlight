using System.Collections.Immutable;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class SettingsCoordinatorTests
{
    sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "porchlight-coord-test-" + Guid.NewGuid().ToString("N"));
        public StorageRoot Root => StorageRoot.InDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }

    static TerminalScheme CustomMocha() => BuiltInTerminalSchemes.Mocha with {
        Ansi = [.. BuiltInTerminalSchemes.Mocha.Ansi.Select((c, i) => i == 1 ? new Rgb(0x12, 0x34, 0x56) : c)]
    };

    [TestMethod]
    public async Task PrecedenceResolvesDefaultsThenPersistedThenCliThenInWindowEdits()
    {
        using var temp = new TempDir();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, """
            [appearance]
            mode = "Dark"
            dark = "Catppuccin Frappe"
            tint_app = true

            [terminal]
            font_families = ["Consolas"]
            font_size = 16
            cursor_shape = "Bar"
            cursor_blink = false

            [terminal.font_features]
            zero = 1
            ss01 = 0
            """, new UTF8Encoding(false));

        // 1. Without CLI overrides, persisted settings beat built-in defaults.
        var store1 = await SettingsStore.OpenAsync(temp.Root);
        var coord1 = new SettingsCoordinator(store1, LaunchAppearanceOverrides.None);
        Assert.AreEqual(ColorMode.Dark, coord1.Mode);
        Assert.IsTrue(coord1.TintApp);
        Assert.AreEqual(BuiltInTerminalSchemes.Dark[0], coord1.ResolveScheme(isSystemLight: true)); // Frappe
        CollectionAssert.AreEqual(new[] { "Consolas" }, coord1.FontFamilies!.Value.ToArray());
        Assert.IsTrue(coord1.CanResetFonts);
        Assert.AreEqual(16m, coord1.FontSize);
        Assert.AreEqual(CursorShape.Bar, coord1.CursorShape);
        Assert.IsFalse(coord1.CursorBlink);
        Assert.AreEqual(1u, coord1.ResolvedFont.Features["zero"]);
        Assert.AreEqual(0u, coord1.ResolvedFont.Features["ss01"]);
        Assert.IsTrue(coord1.CanResetFeatures);

        // 2. With CLI overrides, CLI beats persisted settings per field without mutating SettingsStore.
        var importedScheme = CustomMocha();
        var importedFont = new TerminalFont {
            Face = "Cascadia Mono",
            Size = 11.5m,
            Weight = 500,
            Features = new(StringComparer.Ordinal) { ["cv11"] = 3 }
        };
        var launch = new LaunchAppearanceOverrides {
            ImportedFont = importedFont,
            ImportedScheme = importedScheme,
            Face = "JetBrains Mono",
            Ss01 = 1
        };
        var store2 = await SettingsStore.OpenAsync(temp.Root);
        var coord2 = new SettingsCoordinator(store2, launch);

        Assert.AreEqual(ColorMode.Dark, coord2.Mode); // Persisted mode stays.
        Assert.AreEqual(importedScheme, coord2.ResolveScheme(isSystemLight: false));
        Assert.AreEqual(importedScheme, coord2.ResolveScheme(isSystemLight: true));
        Assert.IsNull(coord2.FontFamilies); // Inheriting launch face, so picker starts empty.
        Assert.IsFalse(coord2.CanResetFonts);
        Assert.AreEqual("JetBrains Mono", coord2.LaunchBaselineFace); // --face beats --wt-font face.
        Assert.AreEqual("JetBrains Mono", coord2.ResolvedFont.Face);
        Assert.AreEqual(11.5m, coord2.FontSize); // --wt-font size beats persisted 16.
        Assert.AreEqual((ushort)500, coord2.ResolvedFont.Weight);
        Assert.AreEqual(3u, coord2.ResolvedFont.Features["cv11"]);
        Assert.AreEqual(1u, coord2.ResolvedFont.Features["ss01"]);
        Assert.IsFalse(coord2.ResolvedFont.Features.ContainsKey("zero"));
        Assert.IsFalse(coord2.CanResetFeatures);

        // 3. Deliberate in-window edits beat CLI overrides, even when choosing the same value that was persisted earlier.
        coord2.SetFontSize(16m);
        Assert.AreEqual(16m, coord2.FontSize);
        coord2.SetFontFamilies(["Consolas"]);
        CollectionAssert.AreEqual(new[] { "Consolas" }, coord2.FontFamilies!.Value.ToArray());
        Assert.IsTrue(coord2.CanResetFonts);
    }

    [TestMethod]
    public async Task EditingOneSettingNeverLeaksCliOverridesOrImportedSchemeToDisk()
    {
        using var temp = new TempDir();
        var importedScheme = CustomMocha();
        var launch = new LaunchAppearanceOverrides {
            ImportedScheme = importedScheme,
            Face = "Consolas, Cascadia Code",
            Ss01 = 1,
            Calt = 0
        };

        var store = await SettingsStore.OpenAsync(temp.Root);
        var coord = new SettingsCoordinator(store, launch);

        // Toggle only tint_app.
        coord.SetTintApp(true);

        // Switch dark bank to built-in Catppuccin Mocha, then back to the colliding "Catppuccin Mocha (imported)" row.
        int builtInMochaIndex = Array.IndexOf(coord.DarkSchemeNames, "Catppuccin Mocha");
        int importedMochaIndex = Array.IndexOf(coord.DarkSchemeNames, "Catppuccin Mocha (imported)");
        Assert.IsGreaterThanOrEqualTo(0, builtInMochaIndex);
        Assert.IsGreaterThanOrEqualTo(0, importedMochaIndex);

        coord.SelectDarkScheme(builtInMochaIndex);
        Assert.AreEqual(BuiltInTerminalSchemes.Mocha, coord.ResolveScheme(isSystemLight: false));
        coord.SelectDarkScheme(importedMochaIndex);
        Assert.AreEqual(importedScheme, coord.ResolveScheme(isSystemLight: false));

        await store.FlushAsync();

        // Relaunch without CLI flags: only tint_app (and built-in dark scheme) should be persisted; zero CLI flags leaked.
        var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        StringAssert.Contains(saved, "tint_app = true");
        Assert.IsFalse(saved.Contains("Consolas", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("ss01", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("calt", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("imported", StringComparison.OrdinalIgnoreCase));

        var reopenedStore = await SettingsStore.OpenAsync(temp.Root);
        var reopened = new SettingsCoordinator(reopenedStore, LaunchAppearanceOverrides.None);
        Assert.IsTrue(reopened.TintApp);
        Assert.AreEqual(BuiltInTerminalSchemes.Mocha, reopened.ResolveScheme(isSystemLight: false));
        Assert.IsNull(reopened.FontFamilies);
        Assert.AreEqual(0u, reopened.ResolvedFont.Features["ss01"]);
        Assert.AreEqual(1u, reopened.ResolvedFont.Features["calt"]);
    }

    [TestMethod]
    public async Task FeatureGesturesLigaturesAlternatesAndResetsPreserveIntentWithoutLeakingLaunchBaseline()
    {
        using var temp = new TempDir();
        var importedFont = new TerminalFont {
            Face = "Cascadia Code",
            Size = 13m,
            Features = new(StringComparer.Ordinal) { ["cv11"] = 3, ["calt"] = 1 }
        };
        var launch = new LaunchAppearanceOverrides { ImportedFont = importedFont, Ss01 = 1 };

        var store = await SettingsStore.OpenAsync(temp.Root);
        var coord = new SettingsCoordinator(store, launch);

        // Removing a chip persists explicit 0; re-adding restores original alternate selector 3.
        coord.SetFeatureEnabled("cv11", false);
        Assert.AreEqual(0u, store.Read(TerminalSettings.Section).FontFeatures["cv11"]);
        Assert.AreEqual(0u, coord.ResolvedFont.Features["cv11"]);
        Assert.IsFalse(store.Read(TerminalSettings.Section).FontFeatures.ContainsKey("ss01"));

        coord.SetFeatureEnabled("cv11", true);
        Assert.AreEqual(3u, store.Read(TerminalSettings.Section).FontFeatures["cv11"]);
        Assert.AreEqual(3u, coord.ResolvedFont.Features["cv11"]);

        // Toggling ligatures updates ONLY CodingLigatures.Tags in one atomic edit; --ss01 is untouched.
        coord.SetLigaturesEnabled(false);
        Assert.IsFalse(coord.LigaturesEnabled);
        var persistedFeatures = store.Read(TerminalSettings.Section).FontFeatures;
        foreach (var tag in CodingLigatures.Tags) Assert.AreEqual(0u, persistedFeatures[tag]);
        Assert.IsFalse(persistedFeatures.ContainsKey("ss01"));
        Assert.AreEqual(1u, coord.ResolvedFont.Features["ss01"]); // CLI --ss01 still active in memory.

        // Editing fonts then resetting clears persisted FontFamilies and restores launch face without writing it.
        coord.SetFontFamilies(["Consolas", "Segoe UI Emoji"]);
        await store.FlushAsync();
        StringAssert.Contains(await File.ReadAllTextAsync(temp.Root.SettingsPath), "font_families");

        coord.ResetFontFamilies();
        Assert.IsNull(coord.FontFamilies);
        Assert.IsFalse(coord.CanResetFonts);
        Assert.AreEqual("Cascadia Code", coord.LaunchBaselineFace);
        Assert.IsNull(store.Read(TerminalSettings.Section).FontFamilies);

        // Reset Features clears persisted FontFeatures and restores launch map in memory without writing it to disk.
        coord.ResetFeatures();
        Assert.IsEmpty(store.Read(TerminalSettings.Section).FontFeatures);
        Assert.IsFalse(coord.CanResetFeatures);
        Assert.AreEqual(3u, coord.ResolvedFont.Features["cv11"]);
        Assert.AreEqual(1u, coord.ResolvedFont.Features["ss01"]);
        Assert.IsTrue(coord.LigaturesEnabled);

        await store.FlushAsync();
        var afterReset = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        Assert.IsFalse(afterReset.Contains("font_families", StringComparison.Ordinal));
        Assert.IsFalse(afterReset.Contains("font_features", StringComparison.Ordinal));
        Assert.IsFalse(afterReset.Contains("cv11", StringComparison.Ordinal));
        Assert.IsFalse(afterReset.Contains("ss01", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ReadingResolvingAndThemeChangesNeverWriteToDiskAndTriStateBlinkStaysNullUntilEdited()
    {
        using var temp = new TempDir();
        var store = await SettingsStore.OpenAsync(temp.Root);
        var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);

        // Simulate opening Settings, reading every property, and flipping OS theme back and forth.
        _ = coord.Mode;
        _ = coord.LightSchemeNames;
        _ = coord.DarkSchemeNames;
        _ = coord.SelectedLightIndex;
        _ = coord.SelectedDarkIndex;
        _ = coord.TintApp;
        _ = coord.ResolveScheme(isSystemLight: true);
        _ = coord.ResolveScheme(isSystemLight: false);
        _ = coord.ResolvedFont;
        _ = coord.LaunchBaselineFace;
        _ = coord.FontSize;
        _ = coord.LigaturesEnabled;
        _ = coord.EnabledIndividualFeatureTags.ToArray();
        _ = coord.CursorShape;
        Assert.IsNull(coord.CursorBlink);
        Assert.IsTrue(coord.CursorBlinkEnabled);

        await store.FlushAsync();
        Assert.IsFalse(Directory.Exists(temp.Path));

        // Explicit blink choice persists false, then true.
        coord.SetCursorBlink(false);
        Assert.IsFalse(coord.CursorBlink);
        Assert.IsFalse(coord.CursorBlinkEnabled);
        await store.FlushAsync();
        StringAssert.Contains(await File.ReadAllTextAsync(temp.Root.SettingsPath), "cursor_blink = false");

        coord.SetCursorBlink(true);
        Assert.IsTrue(coord.CursorBlink);
        Assert.IsTrue(coord.CursorBlinkEnabled);
        await store.FlushAsync();
        StringAssert.Contains(await File.ReadAllTextAsync(temp.Root.SettingsPath), "cursor_blink = true");
    }

    [TestMethod]
    public async Task CliFeatureFlagOverridesPersistedTagUntilDeliberatelyEditedAndExcludedTagsThrow()
    {
        using var temp = new TempDir();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, """
            [terminal.font_features]
            ss01 = 1
            calt = 0
            """, new UTF8Encoding(false));

        var store = await SettingsStore.OpenAsync(temp.Root);
        var coord = new SettingsCoordinator(store, new LaunchAppearanceOverrides { Ss01 = 0 });

        Assert.AreEqual(0u, coord.ResolvedFont.Features["ss01"]);
        Assert.AreEqual(0u, coord.ResolvedFont.Features["calt"]);
        Assert.IsFalse(coord.EnabledIndividualFeatureTags.Contains("ss01"));

        // Editing an unrelated field leaves persisted ss01 = 1 intact on disk.
        coord.SetFontSize(15m);
        await store.FlushAsync();
        Assert.AreEqual(1u, store.Read(TerminalSettings.Section).FontFeatures["ss01"]);

        // Re-enabling ss01 in-window overrides CLI --ss01=0.
        coord.SetFeatureEnabled("ss01", true);
        Assert.AreEqual(1u, coord.ResolvedFont.Features["ss01"]);
        Assert.IsTrue(coord.EnabledIndividualFeatureTags.Contains("ss01"));

        foreach (var excluded in new[] { "calt", "liga", "clig", "dlig", "hlig", "rlig" })
            Assert.ThrowsExactly<ArgumentException>(() => coord.SetFeatureEnabled(excluded, true));
    }
}
