using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Windows.System;

namespace Porchlight.App;

internal sealed record BackstageScope(MachineId MachineId, SpaceId? SpaceId = null, TerminalSessionId? AgentTarget = null)
{
    public bool Contains(BackstageEntry item) => item.OriginMachineId == MachineId &&
        (AgentTarget != null ? item.OriginPaneSessionId == AgentTarget : item.OriginSpaceId == SpaceId);
}

internal sealed class BackstageGroup(IEnumerable<BackstageChoice> rows) : List<BackstageChoice>(rows)
{
    public string Header => this[0].PaneTitle ?? "Closed Terminals";
}

internal sealed record BackstageChoice(TerminalSessionSnapshot Session, TerminalSessionId? OriginPane, string? PaneTitle,
    string Path, MachineSnapshot? ExecutionMachine, bool Current)
{
    public string Title => Session.Title;
    public ProgramIconSpec Icon => ProgramIcon.ForSession(Session);
    public string ProgramName => ProgramIcon.ProgramName(Session);
    public string Caption => string.Join(" · ", new[] { Session.DisplayLocator, Session.Folder }.Where(s => !string.IsNullOrEmpty(s)));
    public bool HasPath => Path.Length > 0;
    public bool ShowLocalIcon => ExecutionMachine is { IsLocal: true };
    public bool ShowRemoteIcon => ExecutionMachine is { IsLocal: false };
    public override string ToString() => Caption.Length == 0 ? Title : $"{Title}, {Caption}";

    public bool Matches(string search)
    {
        bool Contains(string? text) => text?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;
        return Contains(Title) || Contains(Session.DisplayLocator) || Contains(Session.Program?.DisplayName) ||
            Contains(Session.Folder) || Contains(PaneTitle) || Contains(Path);
    }
}

public sealed partial class BackstagePicker : Grid
{
    readonly Flyout flyout = new();
    readonly CollectionViewSource groups = new() { IsSourceGrouped = true };
    readonly BackstageScope scope;
    readonly TerminalSessionId? current;
    BackstageChoice[] items = [];
    bool grouped;
    TerminalSessionId? choice;

    internal BackstagePicker(BackstageScope scope, TerminalSessionId? current, Action<TerminalSessionId?> closed)
    {
        this.scope = scope;
        this.current = current;
        InitializeComponent();
        flyout.Content = this;
        flyout.Opened += (_, _) => BackstageSearch.Focus(FocusState.Programmatic);
        flyout.Closed += (_, _) => closed(choice);
    }

    internal void Show(FrameworkElement anchor, FlyoutPlacementMode placement)
    {
        if (anchor is BackstageStack deck)
        {
            deck.PickerOpen = true;
            flyout.Closed += (_, _) => deck.PickerOpen = false;
        }
        flyout.Placement = placement;
        flyout.ShowAt(anchor);
    }

    internal void Update(MultiplexerSnapshot snapshot, TerminalSessionId? selected, SpaceId? selectedSpace)
    {
        // A deck can change scope without unloading (space switch) or unload without
        // changing scope (agent regrouping). Follow the snapshot, not the visual tree.
        if (flyout.Target is BackstageStack &&
            (scope.SpaceId is { } space && space != selectedSpace ||
             scope.AgentTarget is { } agent && !snapshot.Agents.Any(a => a.SessionId == agent)))
        {
            flyout.Hide();
            return;
        }

        var entries = snapshot.Backstage.Where(scope.Contains).ToArray();
        if (entries.Length == 0) { flyout.Hide(); return; }
        // Filtering out every live pane must not flatten a mixed scope.
        grouped = scope.SpaceId != null && scope.AgentTarget == null && entries.Any(b => b.OriginPaneSessionId != null);
        if (grouped)
        {
            // Selected pane first, then adapter tab order, then survivors of closed tabs.
            var byTab = entries.ToLookup(b => b.OriginPaneSessionId is { } id ? snapshot.FindPlacement(id)!.Tab.Id : (TabId?)null);
            var tabs = snapshot.FindSpace(scope.SpaceId!.Value)!.Tabs;
            entries = [.. tabs.SelectMany(tab => byTab[tab.Id]).OrderByDescending(b => b.OriginPaneSessionId == selected), .. byTab[null]];
        }
        items = entries.Select(entry =>
        {
            var paneTitle = entry.OriginPaneSessionId is { } id ? snapshot.FindPlacement(id)!.Tab.Title : null;
            var path = string.Join(" › ", Ancestors(snapshot, entry).Select(parent => snapshot.Sessions[parent].Title));
            var session = snapshot.Sessions[entry.SessionId];
            var machine = session.ExecutionMachineId == entry.OriginMachineId ? null : snapshot.FindMachine(session.ExecutionMachineId);
            return new BackstageChoice(session, entry.OriginPaneSessionId, paneTitle, path, machine, entry.SessionId == current);
        }).ToArray();
        Filter();
    }

    internal static IEnumerable<TerminalSessionId> Ancestors(MultiplexerSnapshot snapshot, BackstageEntry entry)
    {
        var path = new Stack<TerminalSessionId>();
        while (entry.ParentSessionId is { } parent)
        {
            path.Push(parent);
            entry = snapshot.FindBackstage(parent)!;
        }
        return path;
    }

    void SearchChanged(object sender, TextChangedEventArgs args) => Filter();

    void Filter()
    {
        var search = BackstageSearch.Text.Trim();
        var previous = (Results.SelectedItem as BackstageChoice)?.Session.Id;
        var rows = items.Where(row => row.Matches(search)).ToList();
        if (grouped)
        {
            groups.Source = rows.GroupBy(r => r.OriginPane).Select(g => new BackstageGroup(g)).ToArray();
            Results.ItemsSource = groups.View;
        }
        else Results.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0) return;
        // A split tab's panes can be interleaved before grouping. Select the actual
        // row rather than applying an ungrouped index to the flattened view.
        Results.SelectedItem = rows.FirstOrDefault(r => r.Session.Id == previous) ?? rows[0];
        Results.ScrollIntoView(Results.SelectedItem);
    }

    void Select(int index)
    {
        Results.SelectedIndex = index;
        Results.ScrollIntoView(Results.SelectedItem);
    }

    void PickItem(object sender, ItemClickEventArgs e) => Pick((BackstageChoice)e.ClickedItem);
    void Pick(BackstageChoice row)
    {
        choice = row.Session.Id;
        flyout.Hide();
    }

    void PickerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape: flyout.Hide(); break;
            case VirtualKey.Enter when Results.SelectedItem is BackstageChoice row: Pick(row); break;
            case VirtualKey.Up or VirtualKey.Down when Results.Items.Count > 0:
                Select(Math.Clamp(Results.SelectedIndex + (e.Key == VirtualKey.Down ? 1 : -1), 0, Results.Items.Count - 1));
                break;
            default: return;
        }
        e.Handled = true;
    }
}
