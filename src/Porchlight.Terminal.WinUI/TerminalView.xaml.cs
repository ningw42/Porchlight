using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Porchlight.Terminal.WinUI;

public sealed partial class TerminalView : UserControl, IDisposable
{
    private readonly SurfaceController controller;

    public TerminalView()
    {
        var queue = DispatcherQueue;
        controller = new(action => queue.TryEnqueue(() => action()));
        controller.StateChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
        controller.Faulted += (_, _) => Faulted?.Invoke(this, EventArgs.Empty);
        InitializeComponent();
        GettingFocus += (_, e) =>
        {
            if (IsHidden || !IsInputEnabled) e.TryCancel();
        };
        GotFocus += (_, _) => controller.HasFocus = true;
        LostFocus += (_, _) => controller.HasFocus = false;
    }

    public event EventHandler? StateChanged;
    public event EventHandler? Faulted;
    public TerminalState State => controller.State;
    public TerminalGridSize GridSize => State.GridSize;
    public TerminalCursor Cursor => State.Cursor;

    public void Write(ReadOnlySpan<byte> bytes) => controller.Write(bytes);
    public void Reset() => controller.Reset();
    public string ReadViewportRow(int row) => controller.ReadViewportRow(row);
    public void ResizeGrid(TerminalGridSize size) => controller.ResizeGrid(size);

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
            controller.IsHidden = value;
            Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public bool IsInputEnabled
    {
        get => controller.IsInputEnabled;
        set
        {
            controller.IsInputEnabled = value;
            IsHitTestVisible = IsTabStop = AllowFocusOnInteraction = value;
        }
    }

    public bool IsWindowActive
    {
        get => controller.IsWindowActive;
        set => controller.IsWindowActive = value;
    }

    public void Dispose() => controller.Dispose();
}
