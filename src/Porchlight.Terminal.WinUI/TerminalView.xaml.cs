using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Porchlight.Terminal.WinUI;

public sealed partial class TerminalView : UserControl, IDisposable
{
    private readonly SurfaceController controller;
    private readonly long visibilityToken;
    private bool awaitingLayout;
    private bool disposed;

    public TerminalView()
    {
        InitializeComponent();
        var queue = DispatcherQueue;
        controller = new(action => queue.TryEnqueue(() => action()), new PanelPresentation(Panel));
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
        GettingFocus += (_, e) =>
        {
            if (IsHidden || !IsInputEnabled) e.TryCancel();
        };
        GotFocus += (_, _) => controller.HasFocus = true;
        LostFocus += (_, _) => controller.HasFocus = false;
    }

    public event EventHandler? StateChanged;
    public event EventHandler? Faulted;
    public event EventHandler<TerminalPresentationFailedEventArgs>? PresentationFailed;
    public TerminalState State => controller.State;
    public TerminalGridSize GridSize => State.GridSize;
    public TerminalCellSize CellSize => State.CellSize;
    public TerminalCursor Cursor => State.Cursor;

    public void Write(ReadOnlySpan<byte> bytes) => controller.Write(bytes);
    public void Reset() => controller.Reset();
    public string ReadViewportRow(int row) => controller.ReadViewportRow(row);

    /// <summary>
    /// Connect once, before writing. Workers may start during open, but must
    /// not be awaited there: their writes wait for the returned sink.
    /// </summary>
    public T Connect<T>(Func<TerminalState, ITerminalViewBinding, T> open) where T : class, ITerminalByteSink
        => controller.Connect(open);

    public TerminalInputMode InputMode
    {
        get => controller.InputMode;
        set => controller.InputMode = value;
    }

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

    public bool IsWindowActive
    {
        get => controller.IsWindowActive;
        set => controller.IsWindowActive = value;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        UnregisterPropertyChangedCallback(VisibilityProperty, visibilityToken);
        Panel.LayoutUpdated -= AfterShow;
        controller.Dispose();
    }
}
