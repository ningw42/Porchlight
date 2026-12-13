using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class SettingsCoordinatorTests
{
    static TerminalScheme CustomMocha() => BuiltInTerminalSchemes.Mocha with {
        Ansi = [.. BuiltInTerminalSchemes.Mocha.Ansi.Select((c, i) => i == 1 ? new Rgb(0x12, 0x34, 0x56) : c)]
    };

    [TestMethod]
    public async Task PrecedenceResolvesDefaultsThenPersistedThenCliThenInWindowEdits()
    {
        using var temp = new TempSettingsDirectory();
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
        CollectionAssert.AreEqual(new[] { "Consolas" }, coord1.ResolvedFont.Families.ToArray());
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
            Families = ["Cascadia Mono"],
            Size = 11.5m,
            Weight = 500,
            Features = new(StringComparer.Ordinal) { ["cv11"] = 3 }
        };
        var launch = new LaunchAppearanceOverrides {
            ImportedFont = importedFont,
            ImportedScheme = importedScheme,
            Families = ["JetBrains Mono", "Family, With Comma"],
            Ss01 = 1
        };
        var store2 = await SettingsStore.OpenAsync(temp.Root);
        var coord2 = new SettingsCoordinator(store2, launch);

        Assert.AreEqual(ColorMode.Dark, coord2.Mode); // Persisted mode stays.
        Assert.AreEqual(importedScheme, coord2.ResolveScheme(isSystemLight: false));
        Assert.AreEqual(importedScheme, coord2.ResolveScheme(isSystemLight: true));
        Assert.IsNull(coord2.FontFamilies); // Inheriting launch families, so picker tokens stay empty.
        Assert.IsTrue(coord2.CanResetFonts); // Persisted font_families exists and can be cleared.
        CollectionAssert.AreEqual(new[] { "JetBrains Mono", "Family, With Comma" }, coord2.LaunchBaselineFamilies.ToArray());
        CollectionAssert.AreEqual(new[] { "JetBrains Mono", "Family, With Comma" }, coord2.ResolvedFont.Families.ToArray());
        Assert.AreEqual(11.5m, coord2.FontSize); // --wt-font size beats persisted 16.
        Assert.AreEqual((ushort)500, coord2.ResolvedFont.Weight);
        Assert.AreEqual(3u, coord2.ResolvedFont.Features["cv11"]);
        Assert.AreEqual(1u, coord2.ResolvedFont.Features["ss01"]);
        Assert.IsFalse(coord2.ResolvedFont.Features.ContainsKey("zero"));
        Assert.IsTrue(coord2.CanResetFeatures); // Persisted font_features exists and can be cleared.

        // 3. Deliberate in-window edits beat CLI overrides, even when choosing the same value that was persisted earlier.
        coord2.SetFontSize(16m);
        Assert.AreEqual(16m, coord2.FontSize);
        coord2.SetFontFamilies(["Consolas"]);
        CollectionAssert.AreEqual(new[] { "Consolas" }, coord2.FontFamilies!.Value.ToArray());
        CollectionAssert.AreEqual(new[] { "Consolas" }, coord2.ResolvedFont.Families.ToArray());
        Assert.IsTrue(coord2.CanResetFonts);
    }

    [TestMethod]
    public async Task ResetRemainsAvailableForPersistedOverridesEvenUnderCliFaceOrBaselineMatchingFeatures()
    {
        // Case A: --face session with persisted font_families on disk.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            await File.WriteAllTextAsync(temp.Root.SettingsPath, "[terminal]\nfont_families = [\"Consolas\"]\n", new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, new LaunchAppearanceOverrides { Families = ["Cascadia Code"] });

            Assert.IsNull(coord.FontFamilies);
            CollectionAssert.AreEqual(new[] { "Cascadia Code" }, coord.ResolvedFont.Families.ToArray());
            Assert.IsTrue(coord.CanResetFonts);

            coord.ResetFontFamilies();
            Assert.IsFalse(coord.CanResetFonts);
            CollectionAssert.AreEqual(new[] { "Cascadia Code" }, coord.ResolvedFont.Families.ToArray());
            Assert.IsNull(store.Read(TerminalSettings.Section).FontFamilies);

            await store.FlushAsync();
            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(saved.Contains("font_families", StringComparison.Ordinal));
            Assert.IsFalse(saved.Contains("Cascadia Code", StringComparison.Ordinal));
        }

        // Case B: stored ss01 = 0 matches built-in baseline after reopen, yet Reset Features must still clear it.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            await File.WriteAllTextAsync(temp.Root.SettingsPath, "[terminal.font_features]\nss01 = 0\n", new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);

            Assert.IsTrue(coord.CanResetFeatures);
            coord.ResetFeatures();
            Assert.IsFalse(coord.CanResetFeatures);
            Assert.IsEmpty(store.Read(TerminalSettings.Section).FontFeatures);
            Assert.AreEqual(0u, coord.ResolvedFont.Features["ss01"]);
            Assert.AreEqual(1u, coord.ResolvedFont.Features["calt"]);

            await store.FlushAsync();
            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(saved.Contains("font_features", StringComparison.Ordinal));
            Assert.IsFalse(saved.Contains("ss01", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task EditingOneSettingNeverLeaksCliOverridesOrImportedSchemeToDisk()
    {
        using var temp = new TempSettingsDirectory();
        var importedScheme = CustomMocha();
        var launch = new LaunchAppearanceOverrides {
            ImportedScheme = importedScheme,
            Families = ["Consolas", "Cascadia Code"],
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

        // Relaunch without CLI flags: only tint_app should be persisted; zero CLI flags leaked.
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
        using var temp = new TempSettingsDirectory();
        var importedFont = new TerminalFont {
            Families = ["Cascadia Code"],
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

        // Editing fonts then resetting clears persisted FontFamilies and restores launch families without writing them.
        coord.SetFontFamilies(["Consolas", "Segoe UI Emoji"]);
        await store.FlushAsync();
        StringAssert.Contains(await File.ReadAllTextAsync(temp.Root.SettingsPath), "font_families");

        coord.ResetFontFamilies();
        Assert.IsNull(coord.FontFamilies);
        Assert.IsFalse(coord.CanResetFonts);
        CollectionAssert.AreEqual(new[] { "Cascadia Code" }, coord.LaunchBaselineFamilies.ToArray());
        CollectionAssert.AreEqual(new[] { "Cascadia Code" }, coord.ResolvedFont.Families.ToArray());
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
        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);
        var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);

        // Simulate opening Settings, reading every property, and flipping OS theme back and forth.
        _ = coord.Mode;
        Assert.AreEqual(WindowBackdrop.MicaAlt, coord.Backdrop);
        _ = coord.LightSchemeNames;
        _ = coord.DarkSchemeNames;
        _ = coord.SelectedLightIndex;
        _ = coord.SelectedDarkIndex;
        _ = coord.TintApp;
        _ = coord.ResolveScheme(isSystemLight: true);
        _ = coord.ResolveScheme(isSystemLight: false);
        _ = coord.ResolvedFont;
        _ = coord.LaunchBaselineFamilies;
        _ = coord.FontSize;
        _ = coord.LigaturesEnabled;
        _ = coord.EnabledIndividualFeatureTags.ToArray();
        _ = coord.CursorShape;
        Assert.AreEqual(ScrollbarVisibility.Visible, coord.ScrollbarVisibility);
        Assert.AreEqual(IntenseTextStyle.Bright, coord.IntenseTextStyle);
        Assert.IsNull(coord.CursorBlink);
        Assert.IsTrue(coord.CursorBlinkEnabled);
        Assert.IsFalse(coord.AllowOsc52ClipboardWrite);
        Assert.IsFalse(coord.SetAllowOsc52ClipboardWrite(false));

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
        using var temp = new TempSettingsDirectory();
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

    [TestMethod]
    public async Task ScrollbarVisibilityShortCircuitsUnchangedValidatesEnumAndRoundTripsWithoutLeakingDefaults()
    {
        // 1. Default Visible, unchanged Set returns false without creating files or directories, and invalid enum throws.
        using (var temp = new TempSettingsDirectory())
        {
            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);

            Assert.AreEqual(ScrollbarVisibility.Visible, coord.ScrollbarVisibility);
            Assert.IsFalse(coord.SetScrollbarVisibility(ScrollbarVisibility.Visible));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => coord.SetScrollbarVisibility((ScrollbarVisibility)99));
            await store.FlushAsync();
            Assert.IsFalse(Directory.Exists(temp.Path));

            // Unrelated edit keeps scrollbar_visibility omitted on disk.
            coord.SetFontSize(16m);
            await store.FlushAsync();
            var afterFont = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(afterFont.Contains("scrollbar_visibility", StringComparison.Ordinal));

            // Real change returns true, persists flat key, and repeating the same value returns false.
            Assert.IsTrue(coord.SetScrollbarVisibility(ScrollbarVisibility.Hidden));
            Assert.AreEqual(ScrollbarVisibility.Hidden, coord.ScrollbarVisibility);
            Assert.IsFalse(coord.SetScrollbarVisibility(ScrollbarVisibility.Hidden));
            await store.FlushAsync();

            var afterHidden = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterHidden, "scrollbar_visibility = \"Hidden\"");

            // Reopen restores Hidden, and switching to Always persists and reloads cleanly.
            var reopenedStore = await SettingsStore.OpenAsync(temp.Root);
            var reopened = new SettingsCoordinator(reopenedStore, LaunchAppearanceOverrides.None);
            Assert.AreEqual(ScrollbarVisibility.Hidden, reopened.ScrollbarVisibility);
            Assert.IsFalse(reopened.SetScrollbarVisibility(ScrollbarVisibility.Hidden));
            Assert.IsTrue(reopened.SetScrollbarVisibility(ScrollbarVisibility.Always));
            Assert.AreEqual(ScrollbarVisibility.Always, reopened.ScrollbarVisibility);
            await reopenedStore.FlushAsync();

            var finalStore = await SettingsStore.OpenAsync(temp.Root);
            var finalCoord = new SettingsCoordinator(finalStore, LaunchAppearanceOverrides.None);
            Assert.AreEqual(ScrollbarVisibility.Always, finalCoord.ScrollbarVisibility);
        }

        // 2. Memory-only mode updates live coordinator state without filesystem I/O.
        var memoryStore = await SettingsStore.OpenAsync(null);
        var memoryCoord = new SettingsCoordinator(memoryStore, LaunchAppearanceOverrides.None);
        Assert.AreEqual(ScrollbarVisibility.Visible, memoryCoord.ScrollbarVisibility);
        Assert.IsTrue(memoryCoord.SetScrollbarVisibility(ScrollbarVisibility.Always));
        Assert.AreEqual(ScrollbarVisibility.Always, memoryCoord.ScrollbarVisibility);
        await memoryStore.FlushAsync();
    }

    [TestMethod]
    public async Task ClipboardSettingsPersistOnlyDeliberateChanges()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        var path = temp.Root.SettingsPath;
        await File.WriteAllTextAsync(path, "[terminal]\nfuture = 42 # keep me\n");
        var store = await SettingsStore.OpenAsync(temp.Root);
        var coord = new SettingsCoordinator(store, new LaunchAppearanceOverrides { Families = ["Consolas"], Ss01 = 1 });
        Assert.IsFalse(coord.CopyOnSelection);
        Assert.IsFalse(coord.SetCopyOnSelection(false));
        coord.SetFontSize(16m);
        await store.FlushAsync();
        var unrelated = await File.ReadAllTextAsync(path);
        Assert.IsFalse(unrelated.Contains("copy_on_selection"));
        Assert.IsFalse(unrelated.Contains("allow_osc52_clipboard_write"));

        foreach (bool selection in new[] { true, false })
        {
            Assert.IsTrue(coord.SetCopyOnSelection(selection));
            foreach (bool allowWrite in new[] { true, false })
            {
                Assert.IsTrue(coord.SetAllowOsc52ClipboardWrite(allowWrite));
                await store.FlushAsync();
                var saved = await File.ReadAllTextAsync(path);
                StringAssert.Contains(saved, selection ? "copy_on_selection = true" : "copy_on_selection = false");
                StringAssert.Contains(saved, allowWrite ? "allow_osc52_clipboard_write = true" : "allow_osc52_clipboard_write = false");
                StringAssert.Contains(saved, "future = 42 # keep me");
                Assert.IsFalse(saved.Contains("[terminal.clipboard]"));
                Assert.IsFalse(saved.Contains("font_families"));
                Assert.IsFalse(saved.Contains("ss01"));

                var reopened = await SettingsStore.OpenAsync(temp.Root);
                var restored = new SettingsCoordinator(reopened, LaunchAppearanceOverrides.None);
                Assert.AreEqual(selection, restored.CopyOnSelection);
                Assert.AreEqual(allowWrite, restored.AllowOsc52ClipboardWrite);
                File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
                Assert.IsFalse(restored.SetCopyOnSelection(selection));
                Assert.IsFalse(restored.SetAllowOsc52ClipboardWrite(allowWrite));
                await reopened.FlushAsync();
                Assert.AreEqual(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(path));
            }
        }
    }

    [TestMethod]
    public async Task ClipboardSettingsWorkIndependentlyWithoutSettingsStorage()
    {
        var store = await SettingsStore.OpenAsync(null);
        var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        Assert.IsFalse(coord.CopyOnSelection);
        Assert.IsFalse(coord.SetCopyOnSelection(false));
        Assert.IsFalse(coord.AllowOsc52ClipboardWrite);
        Assert.IsFalse(coord.SetAllowOsc52ClipboardWrite(false));

        Assert.IsTrue(coord.SetAllowOsc52ClipboardWrite(true));
        Assert.IsFalse(coord.CopyOnSelection);
        Assert.IsTrue(coord.SetCopyOnSelection(true));
        Assert.IsTrue(coord.AllowOsc52ClipboardWrite);
        Assert.IsTrue(coord.SetAllowOsc52ClipboardWrite(false));
        await store.FlushAsync();
        Assert.IsTrue(coord.CopyOnSelection);
        Assert.IsFalse(coord.AllowOsc52ClipboardWrite);
    }

    [TestMethod]
    public async Task BackdropShortCircuitsUnchangedValidatesEnumAndWorksInMemoryOnlyMode()
    {
        // 1. Default MicaAlt, unchanged Set returns false without creating files or directories, and invalid enum throws.
        using (var temp = new TempSettingsDirectory())
        {
            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);

            Assert.AreEqual(WindowBackdrop.MicaAlt, coord.Backdrop);
            Assert.IsFalse(coord.SetBackdrop(WindowBackdrop.MicaAlt));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => coord.SetBackdrop((WindowBackdrop)99));
            await store.FlushAsync();
            Assert.IsFalse(Directory.Exists(temp.Path));
        }

        // 2. Memory-only mode updates live coordinator state without filesystem I/O.
        var memoryStore = await SettingsStore.OpenAsync(null);
        var memoryCoord = new SettingsCoordinator(memoryStore, LaunchAppearanceOverrides.None);
        Assert.AreEqual(WindowBackdrop.MicaAlt, memoryCoord.Backdrop);
        Assert.IsFalse(memoryCoord.SetBackdrop(WindowBackdrop.MicaAlt));
        Assert.IsTrue(memoryCoord.SetBackdrop(WindowBackdrop.Mica));
        Assert.AreEqual(WindowBackdrop.Mica, memoryCoord.Backdrop);
        await memoryStore.FlushAsync();
    }

    [TestMethod]
    public async Task IntenseTextStyleShortCircuitsUnchangedValidatesEnumAndRoundTripsWithoutLeakingCliOverrides()
    {
        // 1. Default Bright, unchanged Set returns false without creating files or directories, and invalid enum throws.
        using (var temp = new TempSettingsDirectory())
        {
            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, new LaunchAppearanceOverrides {
                Families = ["Consolas"],
                ImportedScheme = CustomMocha(),
                Ss01 = 1
            });

            Assert.AreEqual(IntenseTextStyle.Bright, coord.IntenseTextStyle);
            Assert.IsFalse(coord.SetIntenseTextStyle(IntenseTextStyle.Bright));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => coord.SetIntenseTextStyle((IntenseTextStyle)99));
            await store.FlushAsync();
            Assert.IsFalse(Directory.Exists(temp.Path));

            // Unrelated edit keeps intense_text_style omitted on disk.
            coord.SetFontSize(16m);
            await store.FlushAsync();
            var afterFont = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(afterFont.Contains("intense_text_style", StringComparison.Ordinal));

            // Real change returns true, persists lowercase wire value without leaking CLI overrides, and repeats return false.
            foreach (var (style, expectedWire) in new[] {
                (IntenseTextStyle.None, "\"none\""),
                (IntenseTextStyle.Bold, "\"bold\""),
                (IntenseTextStyle.All, "\"all\""),
                (IntenseTextStyle.Bright, "\"bright\"")
            })
            {
                Assert.IsTrue(coord.SetIntenseTextStyle(style));
                Assert.AreEqual(style, coord.IntenseTextStyle);
                Assert.IsFalse(coord.SetIntenseTextStyle(style));
                await store.FlushAsync();

                var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
                StringAssert.Contains(saved, $"intense_text_style = {expectedWire}");
                Assert.IsFalse(saved.Contains("Consolas", StringComparison.Ordinal));
                Assert.IsFalse(saved.Contains("ss01", StringComparison.Ordinal));

                var reopened = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None);
                Assert.AreEqual(style, reopened.IntenseTextStyle);
            }
        }

        // 2. Memory-only mode updates live coordinator state without filesystem I/O.
        var memoryStore = await SettingsStore.OpenAsync(null);
        var memoryCoord = new SettingsCoordinator(memoryStore, LaunchAppearanceOverrides.None);
        Assert.AreEqual(IntenseTextStyle.Bright, memoryCoord.IntenseTextStyle);
        Assert.IsFalse(memoryCoord.SetIntenseTextStyle(IntenseTextStyle.Bright));
        Assert.IsTrue(memoryCoord.SetIntenseTextStyle(IntenseTextStyle.All));
        Assert.AreEqual(IntenseTextStyle.All, memoryCoord.IntenseTextStyle);
        await memoryStore.FlushAsync();
    }
}
