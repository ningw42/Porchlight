using System.Text;
using Microsoft.UI.Xaml;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

public sealed partial class MainWindow : Window
{
    private readonly Specimen specimen;
    private readonly byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TerminalSpecimen.vt"));
    private int run;

    public MainWindow()
    {
        InitializeComponent();
        View.InputMode = TerminalInputMode.Disabled;
        specimen = View.Connect((_, binding) => new Specimen(binding));
        View.StateChanged += (_, _) => Refresh();
        Activated += (_, e) => View.IsWindowActive = e.WindowActivationState != WindowActivationState.Deactivated;
        View.Loaded += (_, _) =>
        {
            var scale = View.XamlRoot.RasterizationScale;
            AppWindow.ResizeClient(new((int)(780 * scale), (int)(500 * scale)));
        };
        Closed += (_, _) =>
        {
            specimen.Binding.Dispose();
            View.Dispose();
        };
        Feed();
    }

    private void ToggleVisibility(object sender, RoutedEventArgs args)
    {
        View.IsHidden = !View.IsHidden;
        ToggleHidden.Content = View.IsHidden ? "Show terminal" : "Hide terminal";
        if (View.IsHidden) specimen.Binding.WriteVt("\x1b[6n"u8);
    }

    private void Replay(object sender, RoutedEventArgs args) => Feed();

    private void Feed()
    {
        run++;
        specimen.Binding.Reset();
        specimen.Replies.Clear();
        ReadOnlySpan<byte> text = bytes;
        int split = text.IndexOf("界"u8) + 1;
        specimen.Binding.WriteVt(text[..split]);
        specimen.Binding.WriteVt(text[split..]);
    }

    private void Refresh()
    {
        var state = View.State;
        GridSize.Text = $"{state.GridSize.Columns} × {state.GridSize.Rows}";
        CellSize.Text = $"{state.CellSize.WidthPx} × {state.CellSize.HeightPx} px";
        CursorPosition.Text = $"{state.Cursor.Column}, {state.Cursor.Row}";
        ScreenModes.Text = $"{state.ActiveScreen} · {state.InputModes} · Kitty {state.KittyKeyboardFlags} · Hold {(state.RenderHold ? "on" : "off")}";
        RowPreview.Text = state.GridSize.Rows > 2 ? View.ReadViewportRow(2) : "";
        ProtocolReplies.Text = specimen.Replies.ToString().Replace("\u001b", "ESC");
        UserInput.Text = $"{specimen.InputBytes} bytes";
        SpecimenRun.Text = $"Run {run}";
    }

    private sealed class Specimen(ITerminalViewBinding binding) : ITerminalByteSink
    {
        public ITerminalViewBinding Binding => binding;
        public StringBuilder Replies { get; } = new();
        public int InputBytes { get; private set; }
        public void SendProtocolReply(ReadOnlySpan<byte> bytes) => Replies.Append(Encoding.ASCII.GetString(bytes));
        public void SendUserInput(ReadOnlySpan<byte> bytes) => InputBytes += bytes.Length;
    }
}
