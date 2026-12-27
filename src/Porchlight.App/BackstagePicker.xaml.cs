using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core;
using Porchlight.Multiplexer;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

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
    public Thickness CaptionMargin => new(0, HasTitle ? -1 : 0, 0, 0);
    public Thickness Indent => new(16 * Row.Depth, 0, 0, 0);
    public int ElbowColumn => Row.Depth == 2 ? 1 : 0;
    public bool EndsBranch => Row.HasElbow && !(ElbowColumn == 0 ? Row.OuterRail : Row.InnerRail);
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
    readonly Style itemStyle;
    TerminalSessionId? current;
    BackstageProjection? projection;
    TerminalSessionId? choice;
    BackstageGroup[]? visibleGroups;
    double rowHeight;
    FrameworkElement? anchor;
    Size rootSize;

    internal BackstagePicker(BackstageScope scope, Action<TerminalSessionId?> closed)
    {
        this.scope = scope;
        InitializeComponent();
        itemStyle = Results.ItemContainerStyle;
        flyout.Content = this;
        flyout.Opened += (_, _) =>
        {
            BackstageSearch.Focus(FocusState.Programmatic);
            RevealSelection();
        };
        Results.SizeChanged += (_, _) => RevealSelection();
        flyout.Closed += (_, _) =>
        {
            if (anchor == null) { closed(choice); return; }
            // WinUI dismisses open flyouts when the window resizes. Reuse the query,
            // selection and native placement only while the original source survives.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (anchor is { IsLoaded: true } source && source.XamlRoot.Size != rootSize)
                    Show(source, flyout.Placement);
                else closed(choice);
            });
        };
    }

    internal void Show(FrameworkElement anchor, FlyoutPlacementMode placement)
    {
        this.anchor = anchor;
        rootSize = anchor.XamlRoot.Size;
        double available = rootSize.Height;
        if (placement != FlyoutPlacementMode.RightEdgeAlignedTop)
        {
            double top = anchor.TransformToVisual(null).TransformPoint(default).Y;
            // Allow a flip above the anchor and the standard 4-DIP flyout separation.
            available = Math.Max(top, available - top - anchor.ActualHeight) - 4;
        }
        // Without this constraint WinUI can force the presenter to fill the entire
        // space on one side of the anchor, even when filtering down to one row.
        flyout.FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
        {
            BasedOn = (Style)Resources["PickerPresenter"],
            Setters = { new Setter(MaxHeightProperty, Math.Max(0, available)) }
        };
        flyout.Placement = placement;
        flyout.ShowAt(anchor);
    }

    internal bool IsOpen => anchor != null;
    internal void Hide()
    {
        anchor = null;
        flyout.Hide();
    }

    internal void Update(BackstageCatalog catalog, TerminalSessionId? selected, TerminalSessionId? current)
    {
        this.current = current;
        projection = catalog.Project(scope, selected);
        if (projection.IsEmpty) { Hide(); return; }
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
            visibleGroups = rows.GroupBy(r => r.Row.OriginPane).Select(g => new BackstageGroup(g)).ToArray();
            groups.Source = visibleGroups;
            Results.ItemsSource = groups.View;
        }
        else
        {
            visibleGroups = null;
            Results.ItemsSource = rows;
        }
        Results.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        InvalidateMeasure();
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Select(result.SelectedIndex);
    }

    // The presenter has already resolved placement and deducted its padding and border.
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Results.Visibility == Visibility.Visible)
        {
            Size unconstrained = new(availableSize.Width, double.PositiveInfinity);
            BackstageSearch.Measure(unconstrained);
            Metrics.Measure(unconstrained);
            double detail = DetailLine.DesiredSize.Height;
            double required = Math.Max(40, TitleLine.DesiredSize.Height + detail + 4);
            if (rowHeight != required)
            {
                rowHeight = required;
                Results.ItemContainerStyle = new Style(typeof(ListViewItem))
                {
                    BasedOn = itemStyle,
                    Setters = { new Setter(HeightProperty, rowHeight) }
                };
            }
            double pinned = BackstageSearch.DesiredSize.Height + RowSpacing;
            double heading = visibleGroups == null ? 0 : Math.Max(20, detail);
            double height = BackstagePickerLayout.ResultsHeight(availableSize.Height, pinned, rowHeight, heading,
                visibleGroups?.Select(g => g.Count) ?? [Results.Items.Count]);
            if (Results.Height != height) Results.Height = height;
        }
        return base.MeasureOverride(availableSize);
    }

    void RevealSelection()
    {
        if (Results.SelectedItem != null) Results.ScrollIntoView(Results.SelectedItem);
    }

    void Select(int index)
    {
        Results.SelectedIndex = index;
        RevealSelection();
        if (BackstageSearch.FocusState != FocusState.Unfocused)
            FrameworkElementAutomationPeer.CreatePeerForElement(BackstageSearch)?.RaiseNotificationEvent(
                AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent,
                Results.SelectedItem?.ToString() ?? Empty.Text, "BackstageSelection");
    }

    void PickItem(object sender, ItemClickEventArgs e) => Pick((BackstageChoice)e.ClickedItem);
    void Pick(BackstageChoice row)
    {
        choice = row.Row.Session.Id;
        Hide();
    }

    void PickerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape: Hide(); break;
            case VirtualKey.Enter when Results.SelectedItem is BackstageChoice row: Pick(row); break;
            case VirtualKey.Up or VirtualKey.Down when Results.Items.Count > 0:
                Select(Math.Clamp(Results.SelectedIndex + (e.Key == VirtualKey.Down ? 1 : -1), 0, Results.Items.Count - 1));
                break;
            default: return;
        }
        e.Handled = true;
    }
}
