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
    public void ReleasingExtraModifiersCanLeaveAltGrButNotAnApplicationPreview()
    {
        const RawKeyModifiers altGr = RawKeyModifiers.LeftControl | RawKeyModifiers.RightAlt;
        Assert.IsNull(altGr.Normalize());
        Assert.IsNull((altGr | RawKeyModifiers.Shift).Normalize());
        Assert.AreEqual(KeyModifiers.Ctrl | KeyModifiers.Alt, (altGr | RawKeyModifiers.RightControl).Normalize());
        Assert.AreEqual(KeyModifiers.Ctrl | KeyModifiers.Shift | KeyModifiers.Win,
            (RawKeyModifiers.RightControl | RawKeyModifiers.Shift | RawKeyModifiers.Win).Normalize());
        Assert.AreEqual(KeyModifiers.None, RawKeyModifiers.None.Normalize());
    }

    [TestMethod]
    public void AltGrIsNotAnApplicationShortcutButRealControlAltIs()
    {
        var catalog = new ShortcutAction.Catalog();
        catalog.Define("alternate", KeyChord.Parse("Ctrl+Alt+Q"), ShortcutGroup.Window, "Alternate", "Alternate binding.",
            RepeatPolicy.AllowRepeat,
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
    public async Task RecordedChordRoutesOnlyInTheEditedWindowUntilUnassignedOrRestored()
    {
        var settings = new SettingsCoordinator(await SettingsStore.OpenAsync(null), LaunchAppearanceOverrides.None);
        var (ui, keys) = WithDefaultBindings();
        var (_, other) = WithDefaultBindings();
        var press = new KeyGesture('E', RawKeyModifiers.RightControl | RawKeyModifiers.LeftAlt, false);
        Assert.AreEqual(ShortcutCapture.Chord, press.Capture(out var chord));
        Assert.AreEqual(KeyChord.Parse("Ctrl+Alt+E"), chord);
        Assert.IsEmpty(ui.Events);
        settings.SetShortcut(ShortcutActions.SwitchSidebarMode, chord);
        keys.ApplyBindings(settings.Shortcuts);
        Assert.AreEqual(KeyDisposition.PassThrough, keys.HandleKey(SwitchMode));
        keys.AssertPressAndRepeatConsumed(press);
        Assert.AreEqual(SidebarMode.Agents, ui.CurrentSidebarMode);
        Assert.AreEqual(KeyDisposition.PassThrough, other.HandleKey(press));
        Assert.AreEqual(KeyDisposition.Consumed, other.HandleKey(SwitchMode));

        var altGr = press with { Modifiers = RawKeyModifiers.LeftControl | RawKeyModifiers.RightAlt };
        Assert.AreEqual(ShortcutCapture.Ignore, altGr.Capture(out _));
        Assert.AreEqual(KeyDisposition.PassThrough, keys.HandleKey(altGr));
        Assert.AreEqual(ShortcutCapture.Ignore, (press with { IsRepeat = true }).Capture(out _));
        settings.UnbindShortcut(ShortcutActions.SwitchSidebarMode);
        keys.ApplyBindings(settings.Shortcuts);
        Assert.AreEqual(KeyDisposition.PassThrough, keys.HandleKey(press));
        settings.ResetShortcut(ShortcutActions.SwitchSidebarMode);
        keys.ApplyBindings(settings.Shortcuts);
        keys.AssertPressAndRepeatConsumed(SwitchMode);
        Assert.AreEqual(SidebarMode.Spaces, ui.CurrentSidebarMode);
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
    [DataRow(0xE5, RawKeyModifiers.LeftControl, ShortcutCapture.Ignore)]
    [DataRow(0x11, RawKeyModifiers.LeftControl, ShortcutCapture.Modifier)]
    [DataRow(0xFF, RawKeyModifiers.LeftControl, ShortcutCapture.Unsupported)]
    [DataRow(0x53, RawKeyModifiers.Shift, ShortcutCapture.NeedsModifier)]
    [DataRow(0x87, RawKeyModifiers.None, ShortcutCapture.Chord)]
    [DataRow(0x09, RawKeyModifiers.RightControl, ShortcutCapture.Chord)]
    [DataRow(0x0D, RawKeyModifiers.LeftAlt, ShortcutCapture.Chord)]
    [DataRow(0x1B, RawKeyModifiers.Win, ShortcutCapture.Chord)]
    public async Task OnlyCompleteCandidatesCanBecomeRoutable(int key, RawKeyModifiers raw, ShortcutCapture expected)
    {
        var press = new KeyGesture((ushort)key, raw, false);
        Assert.AreEqual(expected, press.Capture(out var chord));
        var (ui, keys) = WithDefaultBindings();
        Assert.AreEqual(KeyDisposition.PassThrough, keys.HandleKey(press));
        Assert.IsEmpty(ui.Events);
        if (expected != ShortcutCapture.Chord) return;
        var settings = new SettingsCoordinator(await SettingsStore.OpenAsync(null), LaunchAppearanceOverrides.None);
        settings.SetShortcut(ShortcutActions.ToggleSidebar, chord);
        keys.ApplyBindings(settings.Shortcuts);
        keys.AssertPressAndRepeatConsumed(press);
        Assert.IsFalse(ui.IsSidebarOpen);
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
