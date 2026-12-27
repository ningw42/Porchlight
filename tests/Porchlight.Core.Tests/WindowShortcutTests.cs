using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class WindowShortcutTests
{
    static readonly KeyGesture SwitchMode = new('S', RawKeyModifiers.LeftControl | RawKeyModifiers.Shift, false);
    static readonly KeyGesture ToggleSidebar = SwitchMode with { VirtualKey = 'B' };
    static readonly KeyGesture ControlComma = new((ushort)ShortcutKey.OemComma, RawKeyModifiers.LeftControl, false);

    [TestMethod]
    public void SharedBindingsMatchExplicitChoicesInTheInvokingWindowOnly()
    {
        var first = new RecordingWindowUI();
        var second = new RecordingWindowUI();
        var left = first.CreateOperations();
        var right = second.CreateOperations();
        var bindings = ShortcutMap.Resolve(ShortcutSettings.Defaults);
        var leftKeys = new WindowShortcuts(left, bindings);
        var rightKeys = new WindowShortcuts(right, bindings);

        left.SelectSidebarMode(SidebarMode.Agents);
        Assert.AreEqual(KeyDisposition.Consumed, rightKeys.HandleKey(SwitchMode));
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore" }, first.Events);
        CollectionAssert.AreEqual(first.Events, second.Events);

        Assert.AreEqual(KeyDisposition.Consumed, leftKeys.HandleKey(SwitchMode));
        Assert.AreEqual(SidebarMode.Agents, second.CurrentSidebarMode);
        right.SelectSidebarMode(SidebarMode.Spaces);
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore", "capture", "Spaces", "restore" }, first.Events);
        CollectionAssert.AreEqual(first.Events, second.Events);

        Assert.AreEqual(KeyDisposition.Consumed, rightKeys.HandleKey(ToggleSidebar));
        Assert.IsTrue(first.IsSidebarOpen);
        Assert.IsFalse(second.IsSidebarOpen);
    }

    static (RecordingWindowUI UI, WindowShortcuts Shortcuts) WithDefaultBindings()
    {
        var ui = new RecordingWindowUI();
        return (ui, new WindowShortcuts(ui.CreateOperations(), ShortcutMap.Resolve(ShortcutSettings.Defaults)));
    }

    [TestMethod]
    public void SidebarShortcutsPreserveFocusAndRevealTheModeChosenWhileCollapsed()
    {
        var (ui, shortcuts) = WithDefaultBindings();
        shortcuts.AssertPressAndRepeatConsumed(ToggleSidebar);
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(SwitchMode));
        Assert.IsFalse(ui.IsSidebarOpen);
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(ToggleSidebar));
        Assert.IsTrue(ui.IsSidebarOpen);
        Assert.AreEqual(SidebarMode.Agents, ui.CurrentSidebarMode);
        CollectionAssert.AreEqual(new[] { "capture", "hide", "restore", "capture", "Agents", "restore",
            "capture", "show", "restore" }, ui.Events);
    }

    [TestMethod]
    public void MatchedButUnavailableActionsStillConsumeWithoutMovingFocus()
    {
        var (ui, shortcuts) = WithDefaultBindings();
        ui.IsClosing = true;
        foreach (var key in new[] { SwitchMode, ToggleSidebar, ControlComma })
            Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(key));
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod]
    public void CatalogRegistersEveryActionWithUniqueDefaultsAndIds()
    {
        var all = ShortcutActions.All;
        var declared = typeof(ShortcutActions).GetProperties().Where(p => p.PropertyType == typeof(ShortcutAction));
        CollectionAssert.AreEquivalent(declared.Select(p => (ShortcutAction)p.GetValue(null)!).ToArray(), all.ToArray());
        foreach (var action in all)
        {
            StringAssert.Matches(action.Id, new("^[a-z][a-z0-9]*(_[a-z0-9]+)*$"));
            Assert.AreEqual(RepeatPolicy.SuppressRepeat, action.Repeat, action.Id);
        }
        CollectionAssert.AllItemsAreUnique(all.Select(action => action.Id).ToArray());
        CollectionAssert.AllItemsAreUnique(all.Select(action => action.DefaultChord).ToArray());
    }

    [TestMethod]
    public void AltGrIsNotAnApplicationShortcutButRealControlAltIs()
    {
        var catalog = new ShortcutAction.Catalog();
        catalog.Define("alternate", KeyChord.Parse("Ctrl+Alt+Q"), RepeatPolicy.AllowRepeat,
            static operations => operations.ToggleSidebarMode());
        var ui = new RecordingWindowUI { TerminalFocused = false };
        var shortcuts = new WindowShortcuts(ui.CreateOperations(), ShortcutMap.Resolve(new(catalog.All)));
        var altGr = new KeyGesture('Q', RawKeyModifiers.LeftControl | RawKeyModifiers.RightAlt, false);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(altGr));
        foreach (var raw in new[] { RawKeyModifiers.LeftControl | RawKeyModifiers.LeftAlt,
            altGr.Modifiers | RawKeyModifiers.RightControl, altGr.Modifiers | RawKeyModifiers.LeftAlt })
            Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(altGr with { Modifiers = raw, IsRepeat = true }));
        CollectionAssert.AreEqual(new[] { "Agents", "Spaces", "Agents" }, ui.Events);
    }

    [TestMethod]
    public void OnlyTheInitialPressFiresAndOnlyMatchedRepeatsAreSwallowed()
    {
        var (ui, shortcuts) = WithDefaultBindings();
        var rightControl = SwitchMode with { Modifiers = RawKeyModifiers.RightControl | RawKeyModifiers.Shift };
        shortcuts.AssertPressAndRepeatConsumed(rightControl);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(rightControl with { VirtualKey = 'E', IsRepeat = true }));
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore" }, ui.Events);
    }

    [TestMethod]
    public void TypingCopyPasteModifiersAndImeProcessingPassThrough()
    {
        var (ui, shortcuts) = WithDefaultBindings();
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(new('S', RawKeyModifiers.None, false)));
        foreach (ushort key in new ushort[] { 'C', 'V', 0x10, 0x11, 0x12, 0x5B, 0xA3, 0xE5, 0xFF })
            Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(new(key, RawKeyModifiers.LeftControl, false)));
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod]
    public void LoadingBindingsEnablesSidebarModeSwitching()
    {
        var ui = new RecordingWindowUI();
        var shortcuts = new WindowShortcuts(ui.CreateOperations());
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(SwitchMode));
        shortcuts.ApplyBindings(ShortcutMap.Resolve(ShortcutSettings.Defaults));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(SwitchMode));
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore" }, ui.Events);
    }

    [TestMethod]
    public void ControlCommaOpensSettingsOnceWhenReady()
    {
        var (ui, shortcuts) = WithDefaultBindings();
        ui.SettingsReady = false;
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(ControlComma));
        Assert.IsEmpty(ui.Events);
        ui.SettingsReady = true;
        shortcuts.AssertPressAndRepeatConsumed(ControlComma);
        Assert.AreEqual("settings", ui.Events.Single());
    }

    [TestMethod]
    public async Task UnboundAndReassignedChordsFollowTheFileAndStillSuppressRepeats()
    {
        using var temp = new TempSettingsDirectory();
        var store = await temp.OpenSeededAsync("[shortcuts]\nopen_settings = 'none'\ntoggle_sidebar = 'Ctrl+OemComma'\n");
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        var ui = new RecordingWindowUI();
        var shortcuts = new WindowShortcuts(ui.CreateOperations(), settings.Shortcuts);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(ToggleSidebar));
        shortcuts.AssertPressAndRepeatConsumed(ControlComma);
        Assert.IsFalse(ui.IsSidebarOpen);

        settings.ResetShortcut(ShortcutActions.ToggleSidebar);
        shortcuts.ApplyBindings(settings.Shortcuts);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(ControlComma));
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(ControlComma with { IsRepeat = true }));
        CollectionAssert.AreEqual(new[] { "capture", "hide", "restore" }, ui.Events);
        await store.FlushAsync();
        Assert.AreEqual("[shortcuts]\nopen_settings = 'none'\n", await File.ReadAllTextAsync(temp.Root.SettingsPath));
    }
}

static class ShortcutAssertions
{
    public static void AssertPressAndRepeatConsumed(this WindowShortcuts shortcuts, RawKeyModifiers modifiers, ShortcutKey key) =>
        shortcuts.AssertPressAndRepeatConsumed(new((ushort)key, modifiers, false));

    public static void AssertPressAndRepeatConsumed(this WindowShortcuts shortcuts, KeyGesture press)
    {
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(press));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(press with { IsRepeat = true }));
    }
}
