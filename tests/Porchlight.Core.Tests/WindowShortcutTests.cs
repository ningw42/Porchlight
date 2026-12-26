using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class WindowShortcutTests
{
    static readonly KeyGesture Toggle = new('S', RawKeyModifiers.LeftControl | RawKeyModifiers.Shift, false);

    [TestMethod]
    public void SharedBindingsMatchExplicitChoicesInTheInvokingWindowOnly()
    {
        var first = new RecordingWindowUI();
        var second = new RecordingWindowUI();
        var left = new WindowOperations(first, new(), static () => null);
        var right = new WindowOperations(second, new(), static () => null);
        var bindings = ShortcutMap.Resolve(ShortcutSettings.Defaults);
        var leftKeys = new WindowShortcuts(left, bindings);
        var rightKeys = new WindowShortcuts(right, bindings);

        left.SelectSidebarMode(SidebarMode.Agents);
        Assert.AreEqual(KeyDisposition.Consumed, rightKeys.HandleKey(Toggle));
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore" }, first.Events);
        CollectionAssert.AreEqual(first.Events, second.Events);

        Assert.AreEqual(KeyDisposition.Consumed, leftKeys.HandleKey(Toggle));
        Assert.AreEqual(SidebarMode.Agents, second.CurrentSidebarMode);
        right.SelectSidebarMode(SidebarMode.Spaces);
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore", "capture", "Spaces", "restore" }, first.Events);
        CollectionAssert.AreEqual(first.Events, second.Events);
    }

    static (RecordingWindowUI UI, WindowShortcuts Shortcuts) WithDefaultBindings()
    {
        var ui = new RecordingWindowUI();
        return (ui, new WindowShortcuts(new(ui, new(), static () => null), ShortcutMap.Resolve(ShortcutSettings.Defaults)));
    }

    [TestMethod]
    public void MatchedButUnavailableActionsStillConsumeWithoutMovingFocus()
    {
        var (ui, shortcuts) = WithDefaultBindings();
        ui.IsClosing = true;
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(Toggle));
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod]
    public void CatalogRegistersEveryActionWithUniqueDefaultsAndIds()
    {
        var all = ShortcutActions.All;
        var declared = typeof(ShortcutActions).GetProperties().Where(p => p.PropertyType == typeof(ShortcutAction));
        CollectionAssert.AreEquivalent(declared.Select(p => (ShortcutAction)p.GetValue(null)!).ToArray(), all.ToArray());
        foreach (var action in all) StringAssert.Matches(action.Id, new("^[a-z][a-z0-9]*(_[a-z0-9]+)*$"));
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
        var shortcuts = new WindowShortcuts(new(ui, new(), static () => null), ShortcutMap.Resolve(new(catalog.All)));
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
        var toggle = Toggle with { Modifiers = RawKeyModifiers.RightControl | RawKeyModifiers.Shift };
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(toggle));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(toggle with { IsRepeat = true }));
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(toggle with { VirtualKey = 'E', IsRepeat = true }));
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
    public void LoadingBindingsEnablesTheSidebarToggle()
    {
        var ui = new RecordingWindowUI();
        var shortcuts = new WindowShortcuts(new(ui, new(), static () => null));
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(Toggle));
        shortcuts.ApplyBindings(ShortcutMap.Resolve(ShortcutSettings.Defaults));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(Toggle));
        CollectionAssert.AreEqual(new[] { "capture", "Agents", "restore" }, ui.Events);
    }
}
