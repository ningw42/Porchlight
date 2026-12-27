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
    public PickerLabel Header => new(this[0].Row.Header!, this[0].Row.OriginPane == null ? "" : this[0].Search);
}

internal sealed record BackstageChoice(BackstageRow Row, string Search, bool Current)
{
    public PickerLabel Title => new(Row.Session.Title, Search);
    public PickerLabel Caption => new(Row.Locator, Search, Row.Detail);
    public ProgramIconSpec Icon => ProgramIcon.ForSession(Row.Session);
    public string ProgramName => ProgramIcon.ProgramName(Row.Session);
    public bool HasTitle => !string.IsNullOrWhiteSpace(Row.Session.Title);
    public bool HasCaption => Row.Locator.Length > 0 || !string.IsNullOrWhiteSpace(Row.Detail.Value);
    public double MinimumHeight => HasTitle && HasCaption ? 40 : 30;
    public Thickness CaptionMargin => new(0, HasTitle ? -1 : 0, 0, 0);
    public Thickness Indent => new(16 * Row.Depth, 0, 0, 0);
    public int ElbowColumn => Row.Depth == 2 ? 1 : 0;
    public bool ShowLocalIcon => Row.ShowExecution && Row.ExecutionMachine.IsLocal;
    public bool ShowRemoteIcon => Row.ShowExecution && !Row.ExecutionMachine.IsLocal;

    public override string ToString()
    {
        var session = Row.Session;
        return string.Join(", ", new[] { session.Title, session.DisplayLocator, session.Folder, session.Program?.DisplayName,
            new BackstageDetail(BackstageDetailKind.Parent, Row.ParentTitle).ToString(), Row.MatchContext,
            string.IsNullOrWhiteSpace(Row.ExecutionMachine.DisplayName) ? null : $"On {Row.ExecutionMachine.DisplayName}",
            Current ? "Open in card" : null }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
    }
}

public sealed partial class BackstagePicker : Grid
{
    readonly Flyout flyout = new();
    readonly CollectionViewSource groups = new() { IsSourceGrouped = true };
    readonly BackstageScope scope;
    TerminalSessionId? current;
    BackstageProjection? projection;
    TerminalSessionId? choice;

    internal BackstagePicker(BackstageScope scope, Action<TerminalSessionId?> closed)
    {
        this.scope = scope;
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

    internal void Update(BackstageCatalog catalog, TerminalSessionId? selected, TerminalSessionId? current)
    {
        this.current = current;
        projection = catalog.Project(scope, selected);
        if (projection.IsEmpty) { flyout.Hide(); return; }
        Filter();
    }

    void SearchChanged(object sender, TextChangedEventArgs args) => Filter();

    void Filter()
    {
        if (projection == null) return;
        var previous = Results.SelectedItem as BackstageChoice;
        var result = projection.Filter(BackstageSearch.Text, previous?.Row.Session.Id);
        var rows = result.Rows.Select(row => new BackstageChoice(row, result.Search, row.Session.Id == current)).ToArray();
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
            FrameworkElementAutomationPeer.CreatePeerForElement(BackstageSearch)?.RaiseNotificationEvent(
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
