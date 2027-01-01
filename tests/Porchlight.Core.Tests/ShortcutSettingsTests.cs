using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class ShortcutSettingsTests
{
    [TestMethod]
    [DataRow("shortcuts = {}")]
    [DataRow("shortcuts = { future = 42 }")]
    [DataRow("shortcuts.future = 42")]
    [DataRow("['shortcuts']\nfuture = 42")]
    public async Task UnsupportedContainersBlockTheFirstShortcutEditButNotOtherSections(string container)
    {
        using var temp = new TempSettingsDirectory();
        string original = $"{container}\n[appearance]\nmode = 'Light'\n";
        var warnings = new WarningCollector();
        var store = await temp.OpenSeededAsync(original, warnings);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        StringAssert.Contains(warnings.Snapshot().Single(), "[shortcuts]");
        Assert.AreSame(Toggle, settings.Shortcuts[DefaultChord]);
        Assert.AreEqual(ColorMode.Light, settings.Mode);

        settings.UnbindShortcut(Toggle);
        await Assert.ThrowsExactlyAsync<IOException>(store.FlushAsync);
        CollectionAssert.AreEqual(System.Text.Encoding.UTF8.GetBytes(original), await File.ReadAllBytesAsync(temp.Root.SettingsPath));

        settings.SetColorMode(ColorMode.Dark);
        await Assert.ThrowsExactlyAsync<IOException>(store.FlushAsync);
        Assert.AreEqual(original.Replace("'Light'", "\"Dark\""), await File.ReadAllTextAsync(temp.Root.SettingsPath));
    }

    [TestMethod]
    [DataRow("[shortcuts]\n'switch_sidebar_mode' = 'none'")]
    [DataRow("shortcuts.switch_sidebar_mode = 'none'")]
    [DataRow("shortcuts = {switch_sidebar_mode = 'none'}")]
    public async Task ActionKeysMustBeBareAndDirectlyInsideTheShortcutsTable(string entry)
    {
        using var temp = new TempSettingsDirectory();
        var warnings = new WarningCollector();
        var settings = new SettingsCoordinator(await temp.OpenSeededAsync(entry, warnings), LaunchAppearanceOverrides.None);
        StringAssert.Contains(warnings.Snapshot().Single(), "shortcuts.switch_sidebar_mode");
        Assert.AreSame(Toggle, settings.Shortcuts[DefaultChord]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResetRemovesAnExplicitEmptyEntryWithoutWritingTheDefault(bool all)
    {
        using var temp = new TempSettingsDirectory();
        const string prefix = "[shortcuts]\nfuture = 'later' # keep\n";
        var store = await temp.OpenSeededAsync(prefix + "switch_sidebar_mode = ''\n");
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        Assert.AreSame(Toggle, settings.Shortcuts[DefaultChord]);
        if (all) settings.ResetAllShortcuts();
        else settings.ResetShortcut(Toggle);
        await store.FlushAsync();
        Assert.AreEqual(prefix, await File.ReadAllTextAsync(temp.Root.SettingsPath));
    }

    static readonly ShortcutAction Other = new ShortcutAction.Catalog().Define("other", KeyChord.Parse("Ctrl+E"),
        new(ShortcutGroup.Window, "Other", "Other action."), RepeatPolicy.SuppressRepeat, static _ => { });

    [TestMethod]
    public async Task AnExplicitOverrideCanShadowAnUntouchedDefaultButNotAnotherOverride()
    {
        using var temp = new TempSettingsDirectory();
        const string original = "[shortcuts]\nswitch_sidebar_mode = 'Ctrl+E'\n";
        var section = ShortcutSettings.CreateSection([Toggle, Other]);
        var store = await temp.OpenSeededAsync(original);
        var shadowed = ShortcutMap.Resolve(store.Read(section));
        Assert.AreSame(Toggle, shadowed[Other.DefaultChord]);
        Assert.IsNull(shadowed[DefaultChord]);
        await store.FlushAsync();
        Assert.AreEqual(original, await File.ReadAllTextAsync(temp.Root.SettingsPath));

        string duplicate = original + "other = 'ctrl+e'\n";
        var warnings = new WarningCollector();
        store = await temp.OpenSeededAsync(duplicate, warnings);
        var fallback = ShortcutMap.Resolve(store.Read(section));
        StringAssert.Contains(warnings.Snapshot().Single(), "shortcuts.other");
        Assert.AreSame(Other, fallback[Other.DefaultChord]);
        Assert.AreSame(Toggle, fallback[DefaultChord]);
        await store.FlushAsync();
        Assert.AreEqual(duplicate, await File.ReadAllTextAsync(temp.Root.SettingsPath));
    }

    [TestMethod]
    public async Task EffectiveBindingsDistinguishDisplacedDefaultsFromExplicitUnassignments()
    {
        using var temp = new TempSettingsDirectory();
        var store = await temp.OpenSeededAsync("""
            [shortcuts]
            switch_sidebar_mode = 'Ctrl+Shift+T'
            close_current_tab = 'Ctrl+Shift+W'
            next_tab = ''
            """);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        var tab = ShortcutActions.CreateTab;
        var map = settings.Shortcuts;
        Assert.AreEqual(2, ShortcutActions.All.Count(a => map[a].Modified));
        Assert.IsNull(map[tab].Chord);
        Assert.IsFalse(map[tab].Unassigned);
        Assert.AreSame(Toggle, map[tab.DefaultChord]);
        Assert.AreEqual(tab.DefaultChord, map[Toggle].Chord);
        foreach (var action in ShortcutActions.All)
            if (map[action].Chord is { } chord) Assert.AreSame(action, map[chord]);

        settings.UnbindShortcut(tab);
        Assert.IsTrue(settings.Shortcuts[tab].Unassigned);
        Assert.AreSame(Toggle, settings.Shortcuts[tab.DefaultChord]);
        settings.ResetAllShortcuts();
        await store.FlushAsync();
        var reopened = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None);
        foreach (var action in ShortcutActions.All)
        {
            Assert.IsFalse(reopened.Shortcuts[action].Modified);
            Assert.AreSame(action, reopened.Shortcuts[action.DefaultChord]);
        }
    }

    [TestMethod]
    public async Task RestoreRechecksOwnershipAndSettingAFreeDefaultRemovesOnlyTheOverride()
    {
        using var temp = new TempSettingsDirectory();
        const string prefix = "# keep\n[appearance]\nmode = 'Light'\n[shortcuts]\nfuture = 7\n";
        var store = await temp.OpenSeededAsync(prefix + "switch_sidebar_mode = 'Ctrl+Shift+T'\n");
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        var tab = ShortcutActions.CreateTab;
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.ResetShortcut(tab));
        Assert.AreSame(Toggle, settings.Shortcuts[tab.DefaultChord]);
        settings.SetShortcut(Toggle, DefaultChord);
        Assert.AreSame(tab, settings.Shortcuts[tab.DefaultChord]);
        Assert.AreSame(Toggle, settings.Shortcuts[DefaultChord]);
        await store.FlushAsync();
        Assert.AreEqual(prefix, await File.ReadAllTextAsync(temp.Root.SettingsPath));
    }

    [TestMethod]
    public async Task InteractiveEditsCannotStealAnotherEffectiveChord()
    {
        var settings = new SettingsCoordinator(await SettingsStore.OpenAsync(null), LaunchAppearanceOverrides.None);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetShortcut(Other, DefaultChord));
        settings.SetShortcut(Toggle, KeyChord.Parse("Alt+1"));
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetShortcut(Other, KeyChord.Parse("Alt+1")));
        Assert.AreSame(Toggle, settings.Shortcuts[KeyChord.Parse("Alt+1")]);
        Assert.ThrowsExactly<ArgumentException>(() => settings.SetShortcut(Other, KeyChord.Parse("Alt+2")));
        Assert.IsNull(settings.Shortcuts[KeyChord.Parse("Alt+2")]);
    }

    [TestMethod]
    [DataRow("switch_sidebar_mode = 'Ctrl+Invalid'", "switch_sidebar_mode")]
    [DataRow("switch_sidebar_mode = 'S'", "switch_sidebar_mode")]
    [DataRow("switch_sidebar_mode = 7", "switch_sidebar_mode")]
    [DataRow("[shortcuts.nested]\nkey = 1", "nested")]
    [DataRow("switch_sidebar_mode = Ctrl+S", "switch_sidebar_mode")]
    [DataRow("switch_sidebar_mode = [", "switch_sidebar_mode")]
    public async Task BadShortcutsWarnOnStartupAndOnlyBlockShortcutWrites(string bad, string key)
    {
        using var temp = new TempSettingsDirectory();
        string broken = $"[shortcuts]\n{bad}\n";
        string original = $"[appearance]\nmode='Light'\n{broken}[terminal]\nfont_size=18\n[notifications]\nenabled=false\n";
        var warnings = new WarningCollector();
        var store = await temp.OpenSeededAsync(original, warnings);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        string warning = warnings.Snapshot().Single();
        StringAssert.Contains(warning, "[shortcuts]");
        StringAssert.Contains(warning, key);
        Assert.AreSame(Toggle, settings.Shortcuts[DefaultChord]);
        Assert.AreEqual(ColorMode.Light, settings.Mode);
        Assert.AreEqual(18m, settings.FontSize);
        Assert.IsFalse(settings.NotificationOptions.Enabled);
        settings.UnbindShortcut(Toggle);
        await Assert.ThrowsExactlyAsync<IOException>(store.FlushAsync);
        Assert.AreEqual(original, await File.ReadAllTextAsync(temp.Root.SettingsPath));
        settings.SetColorMode(ColorMode.Dark);
        settings.SetFontSize(16);
        settings.SetNotificationsEnabled(true);
        await Assert.ThrowsExactlyAsync<IOException>(store.FlushAsync);
        StringAssert.Contains(await File.ReadAllTextAsync(temp.Root.SettingsPath), broken);
        var reloaded = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None);
        Assert.AreEqual(ColorMode.Dark, reloaded.Mode);
        Assert.AreEqual(16m, reloaded.FontSize);
        Assert.IsTrue(reloaded.NotificationOptions.Enabled);
    }

    [TestMethod]
    public async Task OverridesUnbindsAndResetsOnlyPatchTheSelectedKey()
    {
        using var temp = new TempSettingsDirectory();
        const string original = "# choices\n[appearance]\nmode='Light'\n[shortcuts]\nfuture  =  42 # unknown\nswitch_sidebar_mode  =  '' # mine\n";
        var store = await temp.OpenSeededAsync(original);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        Assert.AreSame(Toggle, settings.Shortcuts[DefaultChord]);
        var replacement = KeyChord.Parse("shift+ctrl+e");
        settings.SetShortcut(Toggle, replacement);
        await store.FlushAsync();
        Assert.AreEqual(original.Replace("''", "\"Ctrl+Shift+E\""), await File.ReadAllTextAsync(temp.Root.SettingsPath));
        var edited = await Reopen();
        Assert.AreSame(Toggle, edited[replacement]);
        Assert.IsNull(edited[DefaultChord]);

        settings.UnbindShortcut(Toggle);
        await store.FlushAsync();
        Assert.AreEqual(original.Replace("''", "\"none\""), await File.ReadAllTextAsync(temp.Root.SettingsPath));
        var unbound = await Reopen();
        Assert.IsNull(unbound[replacement]);
        Assert.IsNull(unbound[DefaultChord]);

        settings.ResetShortcut(Toggle);
        await store.FlushAsync();
        Assert.AreSame(Toggle, (await Reopen())[DefaultChord]);
        var reset = await File.ReadAllTextAsync(temp.Root.SettingsPath);
        StringAssert.StartsWith(reset, original[..original.IndexOf("switch_sidebar_mode", StringComparison.Ordinal)]);
        Assert.DoesNotContain("switch_sidebar_mode", reset);

        settings.UnbindShortcut(Toggle);
        settings.ResetAllShortcuts();
        await store.FlushAsync();
        Assert.AreEqual(reset, await File.ReadAllTextAsync(temp.Root.SettingsPath));

        async Task<ShortcutMap> Reopen() => new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None).Shortcuts;
    }

    static readonly ShortcutAction Toggle = ShortcutActions.SwitchSidebarMode;
    static readonly KeyChord DefaultChord = KeyChord.Parse("Ctrl+Shift+S");

    [TestMethod]
    public async Task ReadingAndResettingInheritedShortcutsDoesNotCreateSettings()
    {
        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        Assert.AreSame(Toggle, settings.Shortcuts[DefaultChord]);
        settings.ResetShortcut(Toggle);
        settings.ResetAllShortcuts();
        await store.FlushAsync();
        Assert.IsFalse(Directory.Exists(temp.Path));
    }
}
