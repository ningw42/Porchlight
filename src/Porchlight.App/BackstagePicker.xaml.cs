using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core;
using Windows.System;

namespace Porchlight.App;

internal sealed record BackstageScope(string MachineId, string? SpaceId = null, string? AgentAddress = null)
{
    public bool Grouped => SpaceId != null && AgentAddress == null;

    public bool Contains(BackstageTerminal item) => item.Origin.Id == MachineId &&
        (AgentAddress != null ? item.Root?.Address == AgentAddress : item.Space?.Id == SpaceId);

    public IEnumerable<BackstageTerminal> Items(MachineDirectory directory, TerminalRef? selected)
    {
        var items = directory.Backstage.Where(Contains);
        if (!Grouped) return items;
        var groups = items.ToLookup(t => t.Root?.Address);
        var tabs = directory.Terminals.Where(t => t.Space.Id == SpaceId && groups.Contains(t.Address))
            .OrderByDescending(t => t.Address == selected?.Address);
        return tabs.SelectMany(t => groups[t.Address]).Concat(groups[null]);
    }
}

internal sealed class BackstageGroup(IEnumerable<BackstageChoice> rows) : List<BackstageChoice>(rows)
{
    public string Header => this[0].Terminal.Root?.Title ?? "Closed Terminals";
}

internal sealed record BackstageChoice(BackstageTerminal Terminal, string Path, bool Current)
{
    public string Title => Terminal.Title;
    public string Caption => Terminal.Folder is { } folder ? $"{Terminal.Address} · {folder}" : Terminal.Address;
    public bool HasPath => Path.Length > 0;
    public override string ToString() => $"{Title}, {Caption}";
}

public sealed partial class BackstagePicker : Grid
{
    readonly Flyout flyout = new();
    readonly CollectionViewSource groups = new() { IsSourceGrouped = true };
    readonly BackstageScope scope;
    readonly TerminalRef? current;
    BackstageTerminal[] items = [];
    TerminalRef? choice;

    internal BackstagePicker(BackstageScope scope, TerminalRef? current, Action<TerminalRef?> closed)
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
        flyout.Placement = placement;
        flyout.ShowAt(anchor);
    }

    internal void Update(MachineDirectory directory, TerminalRef? selected)
    {
        items = scope.Items(directory, selected).ToArray();
        if (items.Length == 0) flyout.Hide();
        Filter();
    }

    internal static IEnumerable<BackstageTerminal> Ancestors(BackstageTerminal terminal)
    {
        var path = new Stack<BackstageTerminal>();
        for (var parent = terminal.Parent; parent != null; parent = parent.Parent) path.Push(parent);
        return path;
    }

    void SearchChanged(object sender, TextChangedEventArgs args) => Filter();

    void Filter()
    {
        var search = BackstageSearch.Text.Trim();
        bool Matches(string? text) => text?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;
        var rows = new List<BackstageChoice>();
        var previous = (Results.SelectedItem as BackstageChoice)?.Terminal.Target;
        foreach (var t in items)
        {
            var path = string.Join(" › ", Ancestors(t).Select(a => a.Title));
            if (!Matches(t.Title) && !Matches(t.Address) && !Matches(t.Program) && !Matches(t.Folder) &&
                !Matches(t.Root?.Title) && !Matches(path)) continue;
            rows.Add(new(t, path, t.Target == current));
        }
        if (scope.Grouped)
        {
            groups.Source = rows.GroupBy(r => r.Terminal.Root?.Address).Select(g => new BackstageGroup(g)).ToArray();
            Results.ItemsSource = groups.View;
        }
        else Results.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count != 0) Select(Math.Max(0, rows.FindIndex(r => r.Terminal.Target == previous)));
    }

    void Select(int index)
    {
        Results.SelectedIndex = index;
        Results.ScrollIntoView(Results.SelectedItem);
    }

    void PickItem(object sender, ItemClickEventArgs e) => Pick((BackstageChoice)e.ClickedItem);
    void Pick(BackstageChoice row)
    {
        choice = row.Terminal.Target;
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
