using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Porchlight.Terminal.WinUI;

public sealed partial class TerminalView : UserControl, IDisposable
{
    private readonly SurfaceController controller;
    private readonly long visibilityToken;
    private XamlRoot? activationRoot;
    private InputActivationListener? activation;
    private bool awaitingLayout;
    private bool disposed;

    public TerminalView()
    {
        InitializeComponent();
        var queue = DispatcherQueue;
        controller = new(action => queue.TryEnqueue(() => action()), new PanelPresentation(Panel, VerticalScrollBar));
        controller.PasteRequested += (_, e) => PasteRequested?.Invoke(this, e);
        controller.FrameCommitted += (_, _) => FrameCommitted?.Invoke(this, EventArgs.Empty);
        controller.StateChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
        controller.Faulted += (_, _) => Faulted?.Invoke(this, EventArgs.Empty);
        controller.PresentationFailed += (_, e) => PresentationFailed?.Invoke(this, e);
        visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => VisibilityChanged());
        Panel.Loaded += (_, _) => SampleViewport();
        Panel.Unloaded += (_, _) =>
        {
            Panel.LayoutUpdated -= AfterShow;
            awaitingLayout = false;
            if (!disposed) controller.SetViewport(null);
        };
        Panel.SizeChanged += (_, _) => SampleViewport();
        Panel.CompositionScaleChanged += (_, _) => SampleViewport();
        DrawingArea.PointerPressed += OnPointerPressed;
        DrawingArea.PointerMoved += OnPointerUpdated;
        DrawingArea.PointerReleased += OnPointerUpdated;
        DrawingArea.PointerWheelChanged += (_, e) =>
        {
            var properties = e.GetCurrentPoint(Panel).Properties;
            if (!properties.IsHorizontalMouseWheel) e.Handled = controller.PointerWheel(properties.MouseWheelDelta);
        };
        DrawingArea.PointerCaptureLost += (_, e) => controller.PointerCanceled(e.Pointer.PointerId);
        DrawingArea.PointerCanceled += (_, e) => controller.PointerCanceled(e.Pointer.PointerId);
        PreviewKeyDown += (_, e) =>
        {
            var status = e.KeyStatus;
            e.Handled = controller.KeyDown(new(e.OriginalKey, (byte)status.ScanCode, status.IsExtendedKey,
                (ushort)status.RepeatCount, status.WasKeyDown));
        };
        PreviewKeyUp += (_, e) =>
        {
            var status = e.KeyStatus;
            e.Handled = controller.KeyUp(new(e.OriginalKey, (byte)status.ScanCode, status.IsExtendedKey));
        };
        CharacterReceived += (_, e) =>
        {
            var status = e.KeyStatus;
            e.Handled = controller.CharacterReceived(e.Character, (byte)status.ScanCode, status.IsExtendedKey,
                (ushort)status.RepeatCount);
        };
        GettingFocus += (_, e) =>
        {
            if (IsHidden || !IsInputEnabled) e.TryCancel();
        };
        Loaded += (_, _) => ObserveActivation();
        Unloaded += (_, _) =>
        {
            DetachActivation();
            controller.IsWindowActive = false;
            controller.HasFocus = false;
        };
        GotFocus += (_, _) =>
        {
            ObserveActivation();
            controller.HasFocus = true;
        };
        LostFocus += (_, _) => controller.HasFocus = false;
    }

    private PointerPosition Position(PointerPoint point) => PointerPosition.FromDips(
        point.Position.X, point.Position.Y, Panel.CompositionScaleX, Panel.CompositionScaleY);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Panel);
        if (!point.Properties.IsPrimary) return;
        if (point.PointerDeviceType == PointerDeviceType.Touch)
        {
            if (controller.CanHandlePointer) e.Handled = Focus(FocusState.Pointer);
            return;
        }
        if (point.PointerDeviceType != PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed) return;
        var pointer = e.Pointer;
        e.Handled = controller.PointerPressed(pointer.PointerId, Position(point),
            e.KeyModifiers.HasFlag(VirtualKeyModifiers.Menu), () => Focus(FocusState.Pointer),
            () => DrawingArea.CapturePointer(pointer) ? new PointerCapture(DrawingArea, pointer) : null);
    }

    private void OnPointerUpdated(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        // With another button held, WinUI reports left-button release as a move.
        var point = e.GetCurrentPoint(Panel);
        e.Handled = controller.PointerUpdated(e.Pointer.PointerId, Position(point), point.Properties.IsLeftButtonPressed);
    }

    private sealed class PointerCapture(UIElement area, Pointer pointer) : IDisposable
    {
        public void Dispose() => area.ReleasePointerCapture(pointer);
    }

    public TerminalState? PresentedState => controller.PresentedState;
    public event EventHandler? FrameCommitted;
    public event EventHandler? StateChanged;
    public event EventHandler? Faulted;
    public event EventHandler<TerminalPresentationFailedEventArgs>? PresentationFailed;
    public TerminalScrollbarVisibility ScrollbarVisibility
    {
        get => VerticalScrollBar.Visibility == Visibility.Visible ? TerminalScrollbarVisibility.Visible : TerminalScrollbarVisibility.Hidden;
        set => VerticalScrollBar.Visibility = value switch
        {
            TerminalScrollbarVisibility.Visible => Visibility.Visible,
            TerminalScrollbarVisibility.Hidden => Visibility.Collapsed,
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        };
    }

    public void ScrollTo(ulong firstRow) => controller.ScrollTo(firstRow);
    public void ScrollToTop() => controller.ScrollToTop();
    public void ScrollToBottom() => controller.ScrollToBottom();
    public void ScrollBy(long delta) => controller.ScrollBy(delta);

    public TerminalAppearance Appearance
    {
        get => controller.Appearance;
        set => TrySetAppearance(value);
    }

    public bool TrySetAppearance(TerminalAppearance appearance) => controller.TrySetAppearance(appearance);
    public TerminalState State => controller.State;
    public TerminalGridSize GridSize => State.GridSize;
    public TerminalCellSize CellSize => State.CellSize;
    public TerminalCursor Cursor => State.Cursor;

    public ITerminalViewBinding OpenReadOnly(TerminalStreamKind kind = TerminalStreamKind.VtRepaint)
        => controller.OpenReadOnly(kind);

    public string ReadViewportRow(int row) => controller.ReadViewportRow(row);
    public bool HasSelection => State.HasSelection;
    public string ReadSelectedText() => controller.ReadSelectedText();
    public void ClearSelection() => controller.ClearSelection();

    /// <summary>
    /// Connect once on the UI thread, before writing. Workers may start during open, but must
    /// not be awaited there: their writes wait for the returned sink.
    /// </summary>
    public T Connect<T>(TerminalStreamKind kind, Func<TerminalState, ITerminalViewBinding, T> open) where T : class, ITerminalByteSink
        => controller.Connect(kind, open);

    public event EventHandler<TerminalPasteRequestedEventArgs>? PasteRequested;

    /// <summary>Paste host-authorized text into a live, visible view, even from a toolbar.</summary>
    public bool TryPaste(string text) => controller.TryPaste(text);

    public bool IsHidden
    {
        get => controller.IsHidden;
        set
        {
            if (disposed || value == IsHidden) return;
            controller.IsHidden = value;
            // Focus callbacks can dispose the view or change IsHidden again.
            if (disposed) return;
            var visibility = controller.IsHidden ? Visibility.Collapsed : Visibility.Visible;
            if (Visibility != visibility) Visibility = visibility;
            else if (!controller.IsHidden) SampleViewport();
        }
    }

    private void VisibilityChanged()
    {
        Panel.LayoutUpdated -= AfterShow;
        awaitingLayout = Visibility == Visibility.Visible && Panel.IsLoaded;
        if (awaitingLayout) Panel.LayoutUpdated += AfterShow;
        else SampleViewport();
    }

    private void AfterShow(object? sender, object args)
    {
        Panel.LayoutUpdated -= AfterShow;
        awaitingLayout = false;
        SampleViewport();
    }

    private void SampleViewport()
    {
        if (disposed || awaitingLayout) return;
        float x = Panel.CompositionScaleX, y = Panel.CompositionScaleY;
        double width = Math.Round(Panel.ActualWidth * x, MidpointRounding.AwayFromZero);
        double height = Math.Round(Panel.ActualHeight * y, MidpointRounding.AwayFromZero);
        controller.SetViewport(Panel.IsLoaded && Visibility == Visibility.Visible && !IsHidden
            && x is > 0 and <= 16 && y is > 0 and <= 16
            && width is > 0 and <= 16384 && height is > 0 and <= 16384
            ? new((uint)width, (uint)height, x, y) : null);
    }

    public bool IsInputEnabled
    {
        get => controller.IsInputEnabled;
        set
        {
            IsHitTestVisible = IsTabStop = AllowFocusOnInteraction = value;
            controller.IsInputEnabled = value;
        }
    }

    private void ObserveActivation()
    {
        if (disposed || !IsLoaded) return;
        var root = XamlRoot;
        if (root != activationRoot)
        {
            DetachActivation();
            activationRoot = root;
            if (root is not null) root.Changed += RootChanged;
        }
        if (root is not null && activation is null)
        {
            if (root.ContentIsland is { } island) activation = InputActivationListener.GetForIsland(island);
            if (activation is null && root.ContentIslandEnvironment is { } environment)
                activation = InputActivationListener.GetForWindowId(environment.AppWindowId);
            if (activation is not null) activation.InputActivationChanged += ActivationChanged;
        }
        controller.IsWindowActive = root?.IsHostVisible == true && activation?.State == InputActivationState.Activated;
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ObserveActivation();
    private void ActivationChanged(InputActivationListener sender, InputActivationListenerActivationChangedEventArgs args)
        => ObserveActivation();

    private void DetachActivation()
    {
        if (activationRoot is not null) activationRoot.Changed -= RootChanged;
        if (activation is not null) activation.InputActivationChanged -= ActivationChanged;
        activation = null;
        activationRoot = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("Dispose the terminal view on its UI thread.");
        disposed = true;
        DetachActivation();
        UnregisterPropertyChangedCallback(VisibilityProperty, visibilityToken);
        Panel.LayoutUpdated -= AfterShow;
        controller.Dispose();
    }
}
