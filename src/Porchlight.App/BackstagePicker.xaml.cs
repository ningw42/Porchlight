using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Windows.System;

namespace Porchlight.App;

internal sealed class BackstageGroup(IEnumerable<BackstageChoice> rows) : List<BackstageChoice>(rows)
{
    public PickerLabel Header => new(this[0].Row.Header!, this[0].Search);
}

internal sealed record BackstageChoice(BackstageRow Row, string Search, bool Current, bool StartsBranch, bool OuterRail, bool InnerRail)
{
    public PickerLabel Title => new(Row.Session.Title, Search);
    public PickerLabel Caption => new(Row.Caption, Search, Row.Detail,
        !string.IsNullOrWhiteSpace(Row.Detail) && Row.Detail == Row.Session.Folder);
    public ProgramIconSpec Icon => ProgramIcon.ForSession(Row.Session);
    public string ProgramName => ProgramIcon.ProgramName(Row.Session);
    public bool HasCaption => Row.Caption.Length > 0;
    public double MinimumHeight => HasCaption ? 40 : 30;
    public Thickness Indent => new(16 * Row.Depth, 0, 0, 0);
    public int ElbowColumn => Row.Depth == 2 ? 1 : 0;
    public bool ShowLocalIcon => Row.ShowExecution && Row.ExecutionMachine.IsLocal;
    public bool ShowRemoteIcon => Row.ShowExecution && !Row.ExecutionMachine.IsLocal;

    public override string ToString()
    {
        var session = Row.Session;
        return string.Join(", ", new[] { session.Title, session.DisplayLocator, session.Folder, session.Program?.DisplayName,
            string.IsNullOrWhiteSpace(Row.ParentTitle) ? null : $"From {Row.ParentTitle}",
            $"On {Row.ExecutionMachine.DisplayName}", Current ? "Open in card" : null }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    public static BackstageChoice[] Create(IReadOnlyList<BackstageRow> rows, string search, TerminalSessionId? current)
    {
        // Carry a rail back from the next visible elbow to its parent. Every recycled
        // item draws its own slice, even if the rest of the family is off screen.
        var choices = new BackstageChoice[rows.Count];
        bool outer = false, inner = false;
        for (int i = rows.Count - 1; i >= 0; --i)
        {
            var row = rows[i];
            bool starts = row.Depth == 0 ? outer : row.Depth == 1 && inner;
            if (row.Depth < 2) inner = false;
            if (row.Depth == 0) outer = false;
            choices[i] = new(row, search, row.Session.Id == current, starts, outer, inner);
            if (row.Depth == 1) outer = true;
            if (row.Depth == 2 && row.HasBranch) inner = true;
        }
        return choices;
    }
}

public sealed partial class BackstagePicker : Grid
{
    readonly Flyout flyout = new();
    readonly CollectionViewSource groups = new() { IsSourceGrouped = true };
    readonly BackstageScope scope;
    readonly TerminalSessionId? current;
    BackstageProjection? projection;
    TerminalSessionId? choice;

    internal BackstagePicker(BackstageScope scope, TerminalSessionId? current, Action<TerminalSessionId?> closed)
    {
        this.scope = scope;
        this.current = current;
        InitializeComponent();
        flyout.FlyoutPresenterStyle = (Style)Resources["PickerPresenter"];
        flyout.Content = this;
        flyout.Opened += (_, _) => BackstageSearch.Focus(FocusState.Programmatic);
        flyout.Closed += (_, _) => closed(choice);
    }

    internal void Show(FrameworkElement anchor, FlyoutPlacementMode placement)
    {
        flyout.Placement = placement;
        flyout.ShowAt(anchor);
    }

    internal bool IsOpen => flyout.IsOpen;
    internal void Hide() => flyout.Hide();

    internal void Update(MultiplexerSnapshot snapshot, TerminalSessionId? selected)
    {
        projection = new(snapshot, scope, selected);
        if (projection.IsEmpty) { flyout.Hide(); return; }
        Filter();
    }

    void SearchChanged(object sender, TextChangedEventArgs args) => Filter();

    void Filter()
    {
        if (projection == null) return;
        var previous = Results.SelectedItem as BackstageChoice;
        var result = projection.Filter(BackstageSearch.Text, previous?.Row.Session.Id);
        var rows = BackstageChoice.Create(result.Rows, BackstageSearch.Text.Trim(), current);
        if (rows.FirstOrDefault()?.Row.Header != null)
        {
            groups.Source = rows.GroupBy(r => r.Row.OriginPane).Select(g => new BackstageGroup(g)).ToArray();
            Results.ItemsSource = groups.View;
        }
        else Results.ItemsSource = rows;
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Select(result.SelectedIndex);
    }

    void Select(int index)
    {
        Results.SelectedIndex = index;
        if (Results.SelectedItem != null) Results.ScrollIntoView(Results.SelectedItem);
        if (BackstageSearch.FocusState != FocusState.Unfocused)
            FrameworkElementAutomationPeer.FromElement(BackstageSearch)?.RaiseNotificationEvent(
                AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent,
                Results.SelectedItem?.ToString() ?? Empty.Text, "BackstageSelection");
    }

    void PickItem(object sender, ItemClickEventArgs e) => Pick((BackstageChoice)e.ClickedItem);
    void Pick(BackstageChoice row)
    {
        choice = row.Row.Session.Id;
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
