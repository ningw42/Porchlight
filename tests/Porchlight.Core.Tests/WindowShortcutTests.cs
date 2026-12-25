using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

[TestClass]
public class WindowShortcutTests
{
    [TestMethod]
    public void NavigationAppliesBeforeUncoveringThePaneAndUnavailableActionsStillConsume()
    {
        var catalog = new ShortcutAction.Catalog();
        catalog.Define("navigate", KeyChord.Parse("F1"), RepeatPolicy.AllowRepeat, BackstagePolicy.Dismiss,
            FocusPolicy.ActionControlled, (selection, _) => new(selection.Refresh()));
        catalog.Define("unavailable", KeyChord.Parse("F2"), RepeatPolicy.AllowRepeat, BackstagePolicy.Dismiss,
            FocusPolicy.Preserve, (_, _) => null);
        using var window = OpenWindow();
        var shortcuts = new WindowShortcuts(window, new(), Chrome, ShortcutMap.Resolve(new(catalog.All)));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(new(0x70, RawKeyModifiers.None, true)));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(new(0x71, RawKeyModifiers.None, false)));
        CollectionAssert.AreEqual(new[] { "transition", "dismiss" }, events);
    }

    [TestMethod]
    public void CatalogRegistersEveryActionWithUniqueDefaultsAndIds()
    {
        var all = ShortcutActions.All;
        Assert.Contains(ShortcutActions.SwitchSidebarMode, all);
        CollectionAssert.AllItemsAreUnique(all.Select(action => action.Id).ToArray());
        CollectionAssert.AllItemsAreUnique(all.Select(action => action.DefaultChord).ToArray());
    }

    [TestMethod]
    public void AltGrIsNotAnApplicationShortcutButRealControlAltIs()
    {
        var catalog = new ShortcutAction.Catalog();
        catalog.Define("alternate", KeyChord.Parse("Ctrl+Alt+Q"), RepeatPolicy.AllowRepeat, BackstagePolicy.Keep,
            FocusPolicy.ActionControlled, (_, _) => new(Update: chrome => chrome.SwitchSidebarMode()));
        using var window = OpenWindow();
        var shortcuts = new WindowShortcuts(window, new(), Chrome, ShortcutMap.Resolve(new(catalog.All)));
        var altGr = new KeyGesture('Q', RawKeyModifiers.LeftControl | RawKeyModifiers.RightAlt, false);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(altGr));
        foreach (var raw in new[] { RawKeyModifiers.LeftControl | RawKeyModifiers.LeftAlt,
            altGr.Modifiers | RawKeyModifiers.RightControl, altGr.Modifiers | RawKeyModifiers.LeftAlt })
            Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(altGr with { Modifiers = raw }));
        CollectionAssert.AreEqual(new[] { "switch", "switch", "switch" }, events);
    }

    [TestMethod]
    public void OnlyTheInitialPressFiresAndOnlyMatchedRepeatsAreSwallowed()
    {
        using var window = OpenWindow();
        var shortcuts = new WindowShortcuts(window, new(), Chrome, ShortcutMap.Resolve(ShortcutSettings.Defaults));
        var toggle = new KeyGesture('S', RawKeyModifiers.RightControl | RawKeyModifiers.Shift, false);
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(toggle));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(toggle with { IsRepeat = true }));
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(toggle with { VirtualKey = 'E', IsRepeat = true }));
        CollectionAssert.AreEqual(new[] { "capture", "switch", "restore" }, events);
    }

    [TestMethod]
    public void TypingCopyPasteModifiersAndImeProcessingPassThrough()
    {
        using var window = OpenWindow();
        var shortcuts = new WindowShortcuts(window, new(), Chrome, ShortcutMap.Resolve(ShortcutSettings.Defaults));
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(new('S', RawKeyModifiers.None, false)));
        foreach (ushort key in new ushort[] { 'C', 'V', 0x10, 0x11, 0x12, 0x5B, 0xA3, 0xE5, 0xFF })
            Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(new(key, RawKeyModifiers.LeftControl, false)));
        Assert.IsEmpty(events);
    }

    readonly List<string> events = [];
    static WindowSelection OpenWindow() => new(new FakeMultiplexer(MultiplexerSnapshot.Connecting(1)), TimeProvider.System, () => { });
    WindowShortcutChrome Chrome => new() {
        ApplyTransition = _ => events.Add("transition"),
        DismissBackstage = () => events.Add("dismiss"),
        ExpandMachine = _ => events.Add("expand"),
        SwitchSidebarMode = () => events.Add("switch"),
        RunPreservingFocus = run => { events.Add("capture"); run(); events.Add("restore"); }
    };

    [TestMethod]
    public void LoadingBindingsEnablesTheSidebarToggleWithoutDismissingBackstageOrMovingFocus()
    {
        using var window = OpenWindow();
        var shortcuts = new WindowShortcuts(window, new(), Chrome);
        var toggle = new KeyGesture('S', RawKeyModifiers.LeftControl | RawKeyModifiers.Shift, false);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(toggle));
        shortcuts.ApplyBindings(ShortcutMap.Resolve(ShortcutSettings.Defaults));
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(toggle));
        CollectionAssert.AreEqual(new[] { "capture", "switch", "restore" }, events);
    }
}
