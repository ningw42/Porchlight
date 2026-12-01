using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class FontPickerTests
{
    static async Task<SettingsCoordinator> CreateCoordinatorAsync(Dictionary<string, uint> launchFeatures)
    {
        var store = await SettingsStore.OpenAsync(null);
        var imported = new TerminalFont {
            Families = ["Cascadia Code"],
            Features = new(launchFeatures, StringComparer.Ordinal)
        };
        return new SettingsCoordinator(store, new LaunchAppearanceOverrides { ImportedFont = imported });
    }

    [TestMethod]
    public void ParseLaunchListForDiscoveryWithoutSplittingQuotedOrEscapedNames()
    {
        string[] names = ["Family, One", "O'Brien", "A\\B", "With  spaces", "Has \"quotes\"", "Consolas"];
        CollectionAssert.AreEqual(names, FontFamilyList.Parse(FontFamilyList.Format(names)).ToArray());
        CollectionAssert.AreEqual(new[] { "Family, One", "With Spaces", "Other,Family" },
            FontFamilyList.Parse("  , 'Family, One' , With   Spaces, Other\\,Family, 'unclosed").ToArray());
    }

    [TestMethod]
    public async Task IndividualChipsAndLigatureSwitchNeverCompeteForTheSameTag()
    {
        var launch = new Dictionary<string, uint> { ["calt"] = 1, ["dlig"] = 0, ["rlig"] = 1, ["ss01"] = 0, ["cv11"] = 3 };
        var coordinator = await CreateCoordinatorAsync(launch);
        CollectionAssert.AreEquivalent(new[] { "cv11" }, coordinator.EnabledIndividualFeatureTags.ToArray());
        Assert.IsFalse(coordinator.CanResetFeatures);
        foreach (var tag in new[] { "calt", "liga", "clig", "dlig", "hlig", "rlig" })
            Assert.ThrowsExactly<ArgumentException>(() => coordinator.SetFeatureEnabled(tag, false));

        coordinator.SetFeatureEnabled("ss01", true);
        coordinator.SetFeatureEnabled("cv11", false);
        coordinator.SetFeatureEnabled("cv11", true);
        foreach (var on in new[] { false, true })
        {
            coordinator.SetLigaturesEnabled(on);
            Assert.AreEqual(on, coordinator.LigaturesEnabled);
            var effective = coordinator.ResolvedFont.Features;
            foreach (var tag in CodingLigatures.Tags) Assert.AreEqual(on ? 1u : 0u, effective[tag]);
            Assert.AreEqual(1u, effective["rlig"]);
            Assert.AreEqual(3u, effective["cv11"]);
            CollectionAssert.AreEquivalent(new[] { "ss01", "cv11" }, coordinator.EnabledIndividualFeatureTags.ToArray());
        }

        coordinator.ResetFeatures();
        Assert.IsFalse(coordinator.CanResetFeatures);
        var restored = coordinator.ResolvedFont.Features;
        Assert.AreEqual(0u, restored["dlig"]);
        Assert.IsFalse(restored.ContainsKey("liga"));
        CollectionAssert.AreEquivalent(new[] { "cv11" }, coordinator.EnabledIndividualFeatureTags.ToArray());
        Assert.AreEqual(0u, launch["ss01"]);
    }

    [TestMethod]
    public async Task ReopenedSessionRestoresPersistedFeatureEditsAndStillResetsToLaunchFeatures()
    {
        using var temp = new TempSettingsDirectory();
        var imported = new TerminalFont {
            Families = ["Cascadia Code"],
            Features = new(StringComparer.Ordinal) { ["cv11"] = 3, ["calt"] = 1 }
        };
        var launch = new LaunchAppearanceOverrides { ImportedFont = imported };

        var firstStore = await SettingsStore.OpenAsync(temp.Root);
        var first = new SettingsCoordinator(firstStore, launch);
        first.SetFeatureEnabled("cv11", false);
        first.SetFeatureEnabled("zero", true);
        await firstStore.FlushAsync();

        // Reopen with persisted overrides (no launch import) and verify persisted state + reset.
        var persistedStore = await SettingsStore.OpenAsync(temp.Root);
        var persisted = new SettingsCoordinator(persistedStore, LaunchAppearanceOverrides.None);
        Assert.IsTrue(persisted.CanResetFeatures);
        CollectionAssert.AreEqual(new[] { "zero" }, persisted.EnabledIndividualFeatureTags.ToArray());
        Assert.AreEqual(0u, persisted.ResolvedFont.Features["cv11"]);
        persisted.ResetFeatures();
        Assert.IsFalse(persisted.CanResetFeatures);
        Assert.IsFalse(persisted.ResolvedFont.Features.ContainsKey("zero"));
        Assert.IsFalse(persisted.ResolvedFont.Features.ContainsKey("cv11"));
    }

    [TestMethod]
    public async Task ReadingTheBinarySwitchDoesNotRewriteDefaultOrMixedLaunchMaps()
    {
        var empty = await CreateCoordinatorAsync([]);
        Assert.IsTrue(empty.LigaturesEnabled);
        Assert.IsEmpty(empty.ResolvedFont.Features);

        var allCommonOff = await CreateCoordinatorAsync(new() { ["liga"] = 0, ["clig"] = 0, ["calt"] = 0 });
        Assert.IsFalse(allCommonOff.LigaturesEnabled); // Optional historical/discretionary ligatures default off.

        var mixed = await CreateCoordinatorAsync(new() { ["liga"] = 0, ["clig"] = 0, ["calt"] = 0, ["hlig"] = 1 });
        Assert.IsTrue(mixed.LigaturesEnabled);
        Assert.IsFalse(mixed.CanResetFeatures);
        mixed.SetFeatureEnabled("kern", false);
        var afterEdit = mixed.ResolvedFont.Features;
        Assert.AreEqual(1u, afterEdit["hlig"]);
        Assert.AreEqual(0u, afterEdit["kern"]);
        Assert.IsFalse(afterEdit.ContainsKey("dlig"));
    }
}
