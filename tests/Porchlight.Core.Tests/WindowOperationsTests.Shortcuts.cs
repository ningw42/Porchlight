using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Tests;

public partial class WindowOperationsTests
{
    const RawKeyModifiers CtrlShift = RawKeyModifiers.LeftControl | RawKeyModifiers.Shift;

    static WindowShortcuts DefaultShortcuts(WindowOperations operations) =>
        new(operations, ShortcutMap.Resolve(ShortcutSettings.Defaults));

    [TestMethod]
    public void NewSpaceShortcutUsesTheCurrentAgentsOwnerNotItsExecutionMachine()
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (Right, AgentStatus.Working));
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var operations = ui.CreateOperations(selection);
        var shortcuts = DefaultShortcuts(operations);
        operations.SelectNextAgent(); // Right runs on Home in a space owned by Remote.

        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.N);

        var request = mux.Requests.Single();
        Assert.AreEqual(Remote, request.Machine);
        Assert.AreEqual(Right, request.Hint);
    }

    [TestMethod]
    public void NewSpaceShortcutNeverFallsBackToAnotherConnectedMachine()
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        selection.FocusPane(Right);
        var (ui, operations) = CoveredWindow(selection);
        var shortcuts = DefaultShortcuts(operations);
        var live = selection.Snapshot;
        mux.Publish(live.Next(live.Capabilities, [Local, Empty with { State = MachineState.Unavailable }],
            [new(WorkSession, Home, "")], [], []));
        selection.Refresh();
        Assert.AreEqual(Remote, selection.Machine);
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.N);

        selection.EnterSpace(null);
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.N);
        Assert.IsTrue(operations.CanCreateSpace(Home));
        Assert.IsEmpty(mux.Requests);
        Assert.IsEmpty(ui.Events);
    }

    [TestMethod]
    public async Task SidebarOverrideShadowsNewTabUntilResetWithoutWritingDefaults()
    {
        using var temp = new TempSettingsDirectory();
        const string inherited = "[shortcuts]\ncreate_tab = ''\n";
        var store = await temp.OpenSeededAsync(inherited + "switch_sidebar_mode = 'Ctrl+Shift+T'\n");
        var settings = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var shortcuts = new WindowShortcuts(ui.CreateOperations(selection), settings.Shortcuts);

        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.T);
        Assert.AreEqual(SidebarMode.Agents, ui.CurrentSidebarMode);
        Assert.IsEmpty(mux.Requests);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(new('S', CtrlShift, false)));

        settings.ResetShortcut(ShortcutActions.SwitchSidebarMode);
        shortcuts.ApplyBindings(settings.Shortcuts);
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.S);
        Assert.AreEqual(SidebarMode.Spaces, ui.CurrentSidebarMode);
        selection.FocusPane(Right);
        shortcuts.AssertPressAndRepeatConsumed(CtrlShift, ShortcutKey.T);
        var request = mux.Requests.Single();
        Assert.AreEqual(Lab, request.Space);
        Assert.AreEqual(Right, request.Hint);
        await store.FlushAsync();
        Assert.AreEqual(inherited, await File.ReadAllTextAsync(temp.Root.SettingsPath));
    }

    [TestMethod]
    public void CloseShortcutDoesNotCloseTheNeighborAfterFocusHandsOff()
    {
        var mux = NavigationCatalog();
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var shortcuts = DefaultShortcuts(ui.CreateOperations(selection));
        selection.EnterSpace(Remote, Lab);
        var close = new KeyGesture('W', CtrlShift, false);
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(close));
        CollectionAssert.AreEqual(new[] { "close focus", "apply" }, ui.Events);
        mux.Closes[Shell].SetResult(new CloseResult.Accepted());
        RemoveShell(mux);
        selection.Refresh();
        Assert.AreEqual(Build, selection.Tab);

        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(close with { IsRepeat = true }));
        Assert.AreEqual(Shell, mux.Closes.Keys.Single());
        Assert.AreEqual(KeyDisposition.Consumed, shortcuts.HandleKey(close));
        Assert.IsTrue(mux.Closes.ContainsKey(Build));
    }

    [TestMethod, DataRow(ShortcutKey.Up), DataRow(ShortcutKey.Down)]
    public void AgentShortcutsFollowTheRosterNotSpaceOrderAndIgnoreAltGr(ShortcutKey key)
    {
        var mux = NavigationCatalog();
        PublishAgents(mux, (WorkSession, AgentStatus.NeedsInput), (Right, AgentStatus.Done), (Left, AgentStatus.Idle));
        using var selection = OpenSelection(mux);
        var ui = new RecordingWindowUI();
        var shortcuts = DefaultShortcuts(ui.CreateOperations(selection));

        var altGr = new KeyGesture((ushort)key, CtrlShift | RawKeyModifiers.RightAlt, false);
        Assert.AreEqual(KeyDisposition.PassThrough, shortcuts.HandleKey(altGr));
        Assert.AreEqual(WorkSession, selection.Focus);
        Assert.IsEmpty(ui.Events);

        shortcuts.AssertPressAndRepeatConsumed(CtrlShift | RawKeyModifiers.LeftAlt, key);
        Assert.AreEqual(key == ShortcutKey.Up ? Left : Right, selection.Focus);
    }
}
