using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    // Reuse headers from at most one displaced strip; never cache a space's membership.
    TabViewItem[] shownTabs = [], previousStrip = [];
    object? closeFocus;

    // A title change must not replace the native tab or steal keyboard focus.
    void ShowTerminalTabs(MultiplexerSnapshot snapshot, IReadOnlyList<TabSnapshot> tabs)
    {
        bool connected = snapshot.Connection == ConnectionState.Connected;
        if (!connected) previousStrip = [];
        var existing = shownTabs.ToDictionary(tab => (TabId)tab.Tag);
        foreach (var tab in previousStrip) existing.TryAdd((TabId)tab.Tag, tab);
        var agents = snapshot.Agents.Select(a => a.SessionId).ToHashSet();
        var next = new TabViewItem[tabs.Count];
        TabViewItem? selected = null;
        for (int i = 0; i < tabs.Count; ++i)
        {
            var item = tabs[i];
            if (!existing.TryGetValue(item.Id, out var tab))
            {
                tab = new TabViewItem { Tag = item.Id, MaxWidth = 240 };
                tab.Tapped += (_, _) =>
                {
                    if (selection.AwaitingCreatedSelection && ReferenceEquals(TerminalTabs.SelectedItem, tab) && tab.Tag is TabId tapped)
                        ChooseTab(tapped);
                    else DismissCard();
                };
                AutomationProperties.SetAutomationId(tab, $"TerminalTab-{item.Id.Value}");
            }
            next[i] = tab;
            var session = snapshot.Sessions[item.Layout.FirstPane()];
            ProgramIcon.SetTab(tab, session, agents.Contains(session.Id));
            tab.IsClosable = selection.CanCloseTab(item.Id);
            if (!Equals(tab.Header, item.Title)) tab.Header = item.Title;
            if (AutomationProperties.GetName(tab) != item.AccessibleLabel)
            {
                AutomationProperties.SetName(tab, item.AccessibleLabel);
                ToolTipService.SetToolTip(tab, item.AccessibleLabel);
            }
            if (item.Id == selection.Tab) selected = tab;
        }
        // Publish a changed strip once, not one WinUI removal/insertion per terminal.
        if (!shownTabs.AsSpan().SequenceEqual(next))
        {
            previousStrip = connected ? shownTabs : [];
            TerminalTabs.TabItemsSource = shownTabs = next;
        }
        // Only reflect the requested terminal view. A refresh (including the selected terminal's exit) never picks one here.
        TerminalTabs.SelectedItem = selected;
        UpdatePaneName(snapshot);
    }

    // A warm view can be ready before the new strip; a cold grant arrives after it.
    void UpdatePaneName(MultiplexerSnapshot snapshot)
    {
        if (viewed is { } pane && TerminalTabs.SelectedItem is TabViewItem { Tag: TabId id } tab &&
            snapshot.FindPlacement(pane)?.Tab.Id == id)
            AutomationProperties.SetName(PaneHost, AutomationProperties.GetName(tab));
    }

    bool CanCreateSpace(MachineId machine) => SettingsReady && selection.CanCreateSpace(machine);
    SpaceId? NewTabTarget => SettingsReady && SelectedSpace is { } space && selection.CanCreateTab(space.Id) ? space.Id : null;

    void CreateSpaceRequested(MachineSpaceGroup group)
    {
        if (!CanCreateSpace(group.Machine.Id)) return;
        Apply(selection.BeginCreateSpace(group.Machine.Id));
        DismissCard();
    }

    void AddTabClicked(TabView sender, object args)
    {
        if (NewTabTarget is not { } space) return;
        Apply(selection.BeginCreateTab(space));
        DismissCard();
    }

    void TerminalCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs e)
    {
        if (updatingSelection || closing || !shownTabs.Contains(e.Tab) || e.Tab.Tag is not TabId id || !selection.CanCloseTab(id)) return;
        if (selection.Tab == id) closeFocus = WindowFocusMarker();
        Apply(selection.BeginCloseTab(id));
    }
}
