using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using PointerButtons = Porchlight.Terminal.WinUI.NativeMethods.PointerButtons;

namespace Porchlight.Terminal.WinUI;

public sealed partial class TerminalView : UserControl, IDisposable
{
    private readonly SurfaceController controller;
    private readonly long visibilityToken;
    private XamlRoot? activationRoot;
    private InputActivationListener? activation;
    private UIElement? keyRoot;
    private readonly KeyEventHandler modifiersChanged;
    private bool awaitingLayout;
    private bool disposed;

    public TerminalView()
    {
        InitializeComponent();
        var queue = DispatcherQueue;
        controller = new(action => queue.TryEnqueue(() => action()), new PanelPresentation(Panel, VerticalScrollBar),
            pointerPlatform: new WinUIPointerPlatform(DrawingArea), requestSender: this,
            compositionPlatform: new WinUITsfPlatform(BindTextServices));
        modifiersChanged = (_, _) => controller.PointerModifiersChanged();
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
        DrawingArea.PointerMoved += (_, e) => OnPointerUpdated(e, isRelease: false);
        DrawingArea.PointerReleased += (_, e) => OnPointerUpdated(e, isRelease: true);
        DrawingArea.PointerEntered += (_, e) =>
        {
            var point = e.GetCurrentPoint(Panel);
            if (IsMouseInput(point.PointerDeviceType)) controller.PointerEntered(Sample(point, e.KeyModifiers));
        };
        DrawingArea.PointerExited += (_, e) =>
        {
            if (IsMouseInput(e.Pointer.PointerDeviceType)) controller.PointerExited(e.Pointer.PointerId);
        };
        DrawingArea.PointerWheelChanged += (_, e) =>
        {
            var point = e.GetCurrentPoint(Panel);
            if (!IsMouseInput(point.PointerDeviceType)) return;
            e.Handled = controller.PointerWheel(Sample(point, e.KeyModifiers), point.Properties.MouseWheelDelta,
                point.Properties.IsHorizontalMouseWheel);
        };
        DrawingArea.PointerCaptureLost += (_, e) => controller.PointerCanceled(e.Pointer.PointerId, captureLost: true);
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
            controller.ConfirmKeyboardFocus();
        };
        LostFocus += (_, _) => controller.HasFocus = false;
    }

    private static bool IsMouseInput(PointerDeviceType type)
        => type is PointerDeviceType.Mouse or PointerDeviceType.Touchpad;

    private PointerPosition Position(PointerPoint point) => PointerPosition.FromDips(
        point.Position.X, point.Position.Y, Panel.CompositionScaleX, Panel.CompositionScaleY);

    private PointerSample Sample(PointerPoint point, VirtualKeyModifiers keys)
    {
        var properties = point.Properties;
        var buttons = PointerButtons.None;
        if (properties.IsLeftButtonPressed) buttons |= PointerButtons.Left;
        if (properties.IsMiddleButtonPressed) buttons |= PointerButtons.Middle;
        if (properties.IsRightButtonPressed) buttons |= PointerButtons.Right;
        if (properties.IsXButton1Pressed) buttons |= PointerButtons.X1;
        if (properties.IsXButton2Pressed) buttons |= PointerButtons.X2;
        KeyModifiers modifiers = 0;
        if (keys.HasFlag(VirtualKeyModifiers.Shift)) modifiers |= KeyModifiers.Shift;
        if (keys.HasFlag(VirtualKeyModifiers.Control)) modifiers |= KeyModifiers.Ctrl;
        if (keys.HasFlag(VirtualKeyModifiers.Menu)) modifiers |= KeyModifiers.Alt;
        if (keys.HasFlag(VirtualKeyModifiers.Windows)) modifiers |= KeyModifiers.Super;
        return new(point.PointerId, Position(point), buttons, modifiers,
            properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Panel);
        if (!point.Properties.IsPrimary) return;
        if (point.PointerDeviceType == PointerDeviceType.Touch)
        {
            if (controller.CanInteractWithScreen) e.Handled = Focus(FocusState.Pointer);
            return;
        }
        if (!IsMouseInput(point.PointerDeviceType)) return;
        var pointer = e.Pointer;
        var sample = Sample(point, e.KeyModifiers);
        bool focused = false;
        void FocusForPress()
        {
            focused = Focus(FocusState.Pointer);
            // GotFocus may be queued. Publish the gain before the click-through report.
            if (focused && !disposed && FocusState != FocusState.Unfocused)
            {
                ObserveActivation();
                controller.HasFocus = true;
            }
        }
        bool handled = controller.PointerPressed(sample, FocusForPress, () => DrawingArea.CapturePointer(pointer)
            ? controller.CaptureLease(sample.Id, () => DrawingArea.ReleasePointerCapture(pointer)) : null);
        e.Handled = handled || (focused && sample.Buttons == PointerButtons.Left);
    }

    private void OnPointerUpdated(PointerRoutedEventArgs e, bool isRelease)
    {
        if (!IsMouseInput(e.Pointer.PointerDeviceType)) return;
        // WinUI reports secondary transitions in a chord as moves.
        e.Handled = controller.PointerUpdated(Sample(e.GetCurrentPoint(Panel), e.KeyModifiers), isRelease);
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

    public bool CopyOnSelection
    {
        get => controller.CopyOnSelection;
        set => controller.CopyOnSelection = value;
    }

    public bool AllowOsc52ClipboardWrite
    {
        get => controller.AllowOsc52ClipboardWrite;
        set => controller.AllowOsc52ClipboardWrite = value;
    }

    public event EventHandler<TerminalClipboardWriteRequestedEventArgs>? ClipboardWriteRequested
    {
        add => controller.ClipboardWriteRequested += value;
        remove => controller.ClipboardWriteRequested -= value;
    }

    public event EventHandler<TerminalHyperlinkRequestedEventArgs>? HyperlinkRequested
    {
        add => controller.HyperlinkRequested += value;
        remove => controller.HyperlinkRequested -= value;
    }

    public event EventHandler<TerminalPasteRequestedEventArgs>? PasteRequested
    {
        add => controller.PasteRequested += value;
        remove => controller.PasteRequested -= value;
    }

    /// <summary>Paste host-authorized text into a live, visible view, even from a toolbar.</summary>
    public TerminalPasteResult TryPaste(string text) => controller.TryPaste(text);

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
        controller.SetViewport(PanelViewport());
    }

    private Viewport? PanelViewport()
    {
        float x = Panel.CompositionScaleX, y = Panel.CompositionScaleY;
        double width = Math.Round(Panel.ActualWidth * x, MidpointRounding.AwayFromZero);
        double height = Math.Round(Panel.ActualHeight * y, MidpointRounding.AwayFromZero);
        return Panel.IsLoaded && Visibility == Visibility.Visible && !IsHidden
            && x is > 0 and <= 16 && y is > 0 and <= 16
            && width is > 0 and <= 16384 && height is > 0 and <= 16384
            ? new((uint)width, (uint)height, x, y) : null;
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
            ObserveModifiers(root?.Content);
            ObserveTextPlacement(root);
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

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        ObserveActivation();
        if (sender == activationRoot) controller.NotifyCompositionLayout();
    }

    private void ActivationChanged(InputActivationListener sender, InputActivationListenerActivationChangedEventArgs args)
        => ObserveActivation();

    // A link can be hovered while keyboard focus belongs to a sibling.
    private void ObserveModifiers(UIElement? root)
    {
        keyRoot?.RemoveHandler(PreviewKeyDownEvent, modifiersChanged);
        keyRoot?.RemoveHandler(PreviewKeyUpEvent, modifiersChanged);
        keyRoot = root;
        keyRoot?.AddHandler(PreviewKeyDownEvent, modifiersChanged, true);
        keyRoot?.AddHandler(PreviewKeyUpEvent, modifiersChanged, true);
    }

    private void DetachActivation()
    {
        ObserveModifiers(null);
        ObserveTextPlacement(null);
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
