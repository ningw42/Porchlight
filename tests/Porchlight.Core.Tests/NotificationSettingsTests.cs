using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;
using Tomlyn;
using Tomlyn.Model;

namespace Porchlight.Core.Tests;

[TestClass]
public class NotificationSettingsTests
{
    [TestMethod]
    [DataRow("[notifications.done]\nsound = Reminder")]
    [DataRow("# comment\n[notifications] # preserve\ndone.sound = Reminder")]
    [DataRow("[notifications]\nenabled=true\n[notifications]\nenabled=false")]
    [DataRow("[notifications.done\nsound='None'")]
    public async Task AppendingASectionAfterDamagedNotificationsKeepsBothSeparate(string broken)
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, broken);
        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        StringAssert.Contains(warnings.Snapshot().Single(), "[notifications]");
        settings.SetColorMode(ColorMode.Dark);
        await store.FlushAsync();
        var text = await File.ReadAllTextAsync(temp.Root.SettingsPath);
        StringAssert.StartsWith(text, broken);
        StringAssert.StartsWith(text[broken.Length..].ReplaceLineEndings("\n"), "\n[appearance]");
        var reopened = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None);
        Assert.AreEqual(ColorMode.Dark, reopened.Mode);
    }

    [TestMethod]
    public async Task MasterOnlySettingsKeepBothDefaultRules()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, "[notifications]\nenabled = false\n");
        var settings = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None);
        Assert.AreEqual(NotificationOptions.Default with { Enabled = false }, settings.NotificationOptions);
    }

    [TestMethod]
    public async Task PartialRulesRoundTripAllSoundsWithoutChangingUnknownKeysOrOtherSections()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        const string original = "[appearance]\nmode='Light'\n[notifications.done]\nenabled = false # quiet\nextra=42\n[notifications.future]\nfoo='unchanged'\n";
        await File.WriteAllTextAsync(temp.Root.SettingsPath, original);
        var store = await SettingsStore.OpenAsync(temp.Root);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        Assert.AreEqual(NotificationOptions.Default with { Done = new(false, NotificationSound.Default) }, settings.NotificationOptions);
        Assert.IsTrue(settings.SetNotificationsEnabled(false));
        Assert.IsTrue(settings.SetNotificationKindEnabled(AttentionKind.NeedsInput, false));
        foreach (var sound in Enum.GetValues<NotificationSound>())
        {
            Assert.IsTrue(settings.SetNotificationKindSound(AttentionKind.Done, sound));
            Assert.IsFalse(settings.SetNotificationKindSound(AttentionKind.Done, sound));
            await store.FlushAsync();
            var text = await File.ReadAllTextAsync(temp.Root.SettingsPath);
            StringAssert.Contains(text, "[appearance]\nmode='Light'\n[notifications.done]\nenabled = false # quiet\nextra=42");
            StringAssert.Contains(text, "[notifications.future]\nfoo='unchanged'");
            StringAssert.Contains(text, $"\"{sound}\"");
            var reopened = await SettingsStore.OpenAsync(temp.Root);
            Assert.AreEqual(new NotificationOptions(false, new(false, NotificationSound.Reminder), new(false, sound)),
                reopened.Read(NotificationSettings.Section));
        }
    }

    [TestMethod]
    [DataRow("enabled", "'true'")]
    [DataRow("needs_input", "false")]
    [DataRow("done", "[]")]
    [DataRow("needs_input.enabled", "1")]
    [DataRow("done.enabled", "'false'")]
    [DataRow("needs_input.sound", "'reminder'")]
    [DataRow("done.sound", "'Sms'")]
    [DataRow("done.sound", "'Silent'")]
    [DataRow("done.sound", "'Alarm'")]
    [DataRow("done.sound", "'Call2'")]
    [DataRow("done.sound", "'1'")]
    [DataRow("done.sound", "1")]
    public void InvalidSettingNamesTheExactKey(string key, string value)
    {
        var table = TomlSerializer.Deserialize<TomlTable>($"{key} = {value}")!;
        var error = Assert.ThrowsExactly<FormatException>(() => NotificationSettings.Section.Decode(table));
        StringAssert.Contains(error.Message, $"notifications.{key}");
    }

    [TestMethod]
    [DataRow("sound = 'Silent'")]
    [DataRow("sound = Reminder")]
    [DataRow("sound = ")]
    [DataRow("sound = \"SMS")]
    [DataRow("sound = [")]
    [DataRow("sound = {")]
    [DataRow("sound = \"\"\"")]
    [DataRow("sound = '''")]
    [DataRow("extra = [\n  [\"x\"]\n]\nsound = Reminder")]
    [DataRow("extra = '''\n[not a header]\n'''\nsound = Reminder")]
    [DataRow("extra = \"\"\"\n[terminal]\nfont_size=48\n\"\"\"\nsound = Reminder")]
    [DataRow("enabled = [", true)]
    [DataRow("enabled = {", true)]
    [DataRow("enabled = \"\"\"", true)]
    [DataRow("enabled = '''", true)]
    public async Task StartupWarningIsolatesBrokenNotificationsAndPreservesTheirBytes(string bad, bool inMaster = false)
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        string master = inMaster ? bad : "enabled=false";
        string prompt = inMaster ? "sound='Mail'" : bad;
        string section = $"[notifications]\n{master}\n[notifications.needs_input]\n{prompt}\n[notifications.done]\nsound='IM'\n".ReplaceLineEndings("\r\n");
        byte[] original = System.Text.Encoding.UTF8.GetBytes($"[appearance]\r\nmode='Light'\r\n{section}[terminal]\r\nfont_size=18\r\n");
        await File.WriteAllBytesAsync(temp.Root.SettingsPath, original);
        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        StringAssert.Contains(warnings.Snapshot().Single(), "[notifications]");
        Assert.AreEqual(NotificationOptions.Default, settings.NotificationOptions);
        Assert.AreEqual(ColorMode.Light, settings.Mode);
        Assert.AreEqual(18m, settings.FontSize);
        settings.SetNotificationsEnabled(false);
        await Assert.ThrowsExactlyAsync<IOException>(store.FlushAsync);
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(temp.Root.SettingsPath));
        settings.SetColorMode(ColorMode.Dark);
        settings.SetFontSize(16);
        await Assert.ThrowsExactlyAsync<IOException>(store.FlushAsync);
        StringAssert.Contains(await File.ReadAllTextAsync(temp.Root.SettingsPath), section);
        var reopened = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None);
        Assert.AreEqual(ColorMode.Dark, reopened.Mode);
        Assert.AreEqual(16m, reopened.FontSize);
    }

    [TestMethod]
    public async Task MemoryOnlyChangesRetainIndependentRulesWhenMasterIsOff()
    {
        var store = await SettingsStore.OpenAsync(null);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        settings.SetNotificationsEnabled(false);
        settings.SetNotificationKindEnabled(AttentionKind.Done, false);
        settings.SetNotificationKindSound(AttentionKind.NeedsInput, NotificationSound.IM);
        settings.SetNotificationsEnabled(true);
        await store.FlushAsync();
        Assert.AreEqual(new NotificationOptions(true, new(true, NotificationSound.IM), new(false, NotificationSound.Default)),
            settings.NotificationOptions);
    }

    [TestMethod]
    public async Task BrowsingAndReselectingDefaultsNeverCreatesSettings()
    {
        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        Assert.AreEqual(new NotificationOptions(true, new(true, NotificationSound.Reminder), new(true, NotificationSound.Default)),
            settings.NotificationOptions);
        Assert.IsFalse(settings.SetNotificationsEnabled(true));
        Assert.IsFalse(settings.SetNotificationKindEnabled(AttentionKind.Done, true));
        Assert.IsFalse(settings.SetNotificationKindSound(AttentionKind.NeedsInput, NotificationSound.Reminder));
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.SetNotificationKindEnabled((AttentionKind)99, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.SetNotificationKindSound(AttentionKind.Done, (NotificationSound)99));
        await store.FlushAsync();
        Assert.IsFalse(Directory.Exists(temp.Path));
    }
}
