using CommunityToolkit.WinUI;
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
using Windows.Graphics;
using Windows.Win32;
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
    (int X, int Y)? lastPointer;
    double rowHeight;
    double headingHeight;
    double pinnedHeight;
    FrameworkElement? anchor;
    FlyoutPlacementMode preferredPlacement;
    Size rootSize;
    double anchorTop;
    bool reposition;

    internal BackstagePicker(BackstageScope scope, Action<TerminalSessionId?> closed)
    {
        this.scope = scope;
        InitializeComponent();
        itemStyle = Results.ItemContainerStyle;
        AddHandler(PointerMovedEvent, new PointerEventHandler(PickerPointerMoved), handledEventsToo: true);
        PointerExited += (_, e) => { if (!e.IsGenerated) lastPointer = null; };
        flyout.Content = this;
        flyout.Opened += (_, _) =>
        {
            BackstageSearch.Focus(FocusState.Programmatic);
            RevealSelection();
        };
        Results.SizeChanged += (_, _) =>
        {
            // In the partial-row exception a sticky heading can hide the entire viewport.
            if (Results.ItemsPanelRoot is ItemsStackPanel panel)
                panel.AreStickyGroupHeadersEnabled = Results.ActualHeight >= rowHeight + headingHeight;
            RevealSelection();
        };
        LayoutUpdated += (_, _) =>
        {
            if (!flyout.IsOpen || reposition || anchor is not { IsLoaded: true } source ||
                preferredPlacement == FlyoutPlacementMode.RightEdgeAlignedTop || source.XamlRoot.Size != rootSize) return;

            // Recheck with the attached controls' actual text metrics. A new heading or
            // text scale can require side placement without moving the anchor at all.
            if (source.TransformToVisual(null).TransformPoint(default).Y != anchorTop ||
                (Results.Visibility == Visibility.Visible && ResolvePlacement(source).Placement != flyout.Placement))
            {
                reposition = true;
                flyout.Hide();
            }
        };
        flyout.Closed += (_, _) =>
        {
            flyout.XamlRoot.Changed -= RootChanged;
            if (anchor is not { IsLoaded: true, Visibility: Visibility.Visible } || (!reposition && anchor.XamlRoot.Size == rootSize))
            {
                closed(choice);
                return;
            }
            // WinUI dismisses open flyouts when the window resizes. Reuse the query,
            // selection and native placement only while the original source survives.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (anchor is { IsLoaded: true, Visibility: Visibility.Visible } source)
                    Show(source, preferredPlacement);
                else closed(choice);
            });
        };
    }

    void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        // The window can already be back at its original size by Flyout.Closed.
        if (sender.Size != rootSize) reposition = true;
    }

    internal void Show(FrameworkElement anchor, FlyoutPlacementMode placement)
    {
        this.anchor = anchor;
        preferredPlacement = placement;
        rootSize = anchor.XamlRoot.Size;
        anchorTop = anchor.TransformToVisual(null).TransformPoint(default).Y;
        // A disconnected template can report zero while reopening. Keep the last
        // attached measurements until the presenter measures the picker again.
        if (rowHeight == 0)
        {
            XamlRoot = anchor.XamlRoot;
            BackstageSearch.ApplyTemplate();
            MeasureContent();
        }
        reposition = false;
        var (resolved, available) = ResolvePlacement(anchor);
        // Without this constraint WinUI can force the presenter to fill the entire
        // space on one side of the anchor, even when filtering down to one row.
        flyout.FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
        {
            BasedOn = (Style)Resources["PickerPresenter"],
            Setters = { new Setter(MaxHeightProperty, Math.Max(0, available)) }
        };
        flyout.Placement = resolved;
        // Opening or repositioning the flyout under the cursor is not a pointer move.
        lastPointer = PInvoke.GetCursorPos(out var cursor) ? (cursor.X, cursor.Y) : null;
        flyout.ShowAt(anchor);
        flyout.XamlRoot.Changed += RootChanged;
    }

    (FlyoutPlacementMode Placement, double Height) ResolvePlacement(FrameworkElement source)
    {
        if (preferredPlacement == FlyoutPlacementMode.RightEdgeAlignedTop) return (preferredPlacement, rootSize.Height);

        // Allow a flip above the anchor and the standard 4-DIP flyout separation.
        double vertical = Math.Max(anchorTop, rootSize.Height - anchorTop - source.ActualHeight) - 4;
        var border = (Thickness)Application.Current.Resources["FlyoutBorderThemeThickness"];
        var padding = (Thickness)Resources["PickerPadding"];
        double frame = padding.Top + padding.Bottom + border.Top + border.Bottom;
        if (vertical >= pinnedHeight + headingHeight + rowHeight + frame) return (preferredPlacement, vertical);

        var side = preferredPlacement == FlyoutPlacementMode.BottomEdgeAlignedRight
            ? FlyoutPlacementMode.LeftEdgeAlignedTop : FlyoutPlacementMode.RightEdgeAlignedTop;
        return (side, rootSize.Height);
    }

    internal bool IsActive => anchor != null;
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
            groups.Source = rows.GroupBy(r => r.Row.OriginPane).Select(g => new BackstageGroup(g)).ToArray();
            Results.ItemsSource = groups.View;
        }
        else
        {
            Results.ItemsSource = rows;
            groups.Source = null;
        }
        Results.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        InvalidateMeasure();
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Select(result.SelectedIndex);
    }

    void MeasureContent()
    {
        Size unconstrained = new(Width, double.PositiveInfinity);
        BackstageSearch.Measure(unconstrained);
        pinnedHeight = BackstageSearch.DesiredSize.Height + RowSpacing;
        Metrics.Measure(unconstrained);
        headingHeight = groups.Source == null ? 0 : HeadingLine.DesiredSize.Height;
        double required = Math.Max(40, TitleLine.DesiredSize.Height + DetailLine.DesiredSize.Height + 4);
        if (rowHeight == required) return;
        rowHeight = required;
        Results.ItemContainerStyle = new Style(typeof(ListViewItem))
        {
            BasedOn = itemStyle,
            Setters = { new Setter(HeightProperty, rowHeight) }
        };
    }

    // The presenter has already deducted its padding and border from the constraint.
    protected override Size MeasureOverride(Size availableSize)
    {
        var search = GridLength.Auto;
        if (Results.Visibility == Visibility.Visible)
        {
            MeasureContent();
            double height = BackstagePickerLayout.ResultsHeight(availableSize.Height, pinnedHeight, rowHeight, headingHeight,
                (groups.Source as BackstageGroup[])?.Select(g => g.Count) ?? [Results.Items.Count]);
            if (availableSize.Height <= pinnedHeight)
                search = new GridLength(Math.Max(0, availableSize.Height - height - RowSpacing));
            if (Results.Height != height) Results.Height = height;
        }
        if (RowDefinitions[0].Height != search) RowDefinitions[0].Height = search;
        return base.MeasureOverride(availableSize);
    }

    void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        // Native single selection allows the last selection to be removed by UIA or Ctrl+Space.
        if (Results.SelectedIndex < 0 && e.RemovedItems is [BackstageChoice previous] && Results.Items.Contains(previous))
            Results.SelectedItem = previous;
    }

    void RevealSelection()
    {
        if (Results.SelectedItem != null) Results.ScrollIntoView(Results.SelectedItem);
    }

    void PickerPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Compare the event's screen pixel: resizing can shift the window origin,
        // and the live cursor can already be ahead of a queued move.
        if (e.IsGenerated) return;
        var point = e.GetCurrentPoint(null);
        var hit = point.IsInContact ? null : e.OriginalSource as DependencyObject;
        TrackPointer(hit, XamlRoot.CoordinateConverter.ConvertLocalToScreen(point.Position));
    }

    internal void TrackPointer(DependencyObject? hit, PointInt32 pixel)
    {
        if (lastPointer == (pixel.X, pixel.Y)) return;
        lastPointer = (pixel.X, pixel.Y);
        if (hit?.FindAscendantOrSelf<ListViewItem>() is not { } item) return;
        int index = Results.IndexFromContainer(item);
        if (index < 0 || index == Results.SelectedIndex) return;

        // ListView synchronously focuses the selection and scrolls clipped rows
        // even if focus is cancelled. Preserve both before the next paint.
        static void KeepFocus(UIElement sender, GettingFocusEventArgs args) => args.TryCancel();
        var scroll = item.FindAscendant<ScrollViewer>()!;
        double offset = scroll.VerticalOffset;
        Results.GettingFocus += KeepFocus;
        try { Select(index, reveal: false); }
        finally { Results.GettingFocus -= KeepFocus; }
        if (scroll.VerticalOffset != offset) scroll.ChangeView(null, offset, null, disableAnimation: true);
    }

    void Select(int index, bool reveal = true)
    {
        Results.SelectedIndex = index;
        if (reveal) RevealSelection();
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
