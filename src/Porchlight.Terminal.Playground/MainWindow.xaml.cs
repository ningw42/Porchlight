using System.Text;
using Microsoft.UI.Xaml;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

public sealed partial class MainWindow : Window
{
    private readonly Specimen specimen;
    private int run;

    public MainWindow()
    {
        InitializeComponent();
        View.InputMode = TerminalInputMode.Disabled;
        specimen = View.Connect((_, binding) => new Specimen(binding));
        View.StateChanged += (_, _) => Refresh();
        Closed += (_, _) =>
        {
            specimen.Binding.Dispose();
            View.Dispose();
        };
        AppWindow.Resize(new(780, 530));
        Feed();
    }

    private void Replay(object sender, RoutedEventArgs args) => Feed();

    private void Feed()
    {
        run++;
        specimen.Binding.Reset();
        specimen.Replies.Clear();
        ReadOnlySpan<byte> text = "\u001b[?2004h\u001b[3;1H\u001b[1;36mHello, 界"u8;
        specimen.Binding.WriteVt(text[..^2]);
        specimen.Binding.WriteVt(text[^2..]);
        specimen.Binding.WriteVt("!\u001b[0m\u001b[6n"u8);
    }

    private void Refresh()
    {
        var state = View.State;
        GridSize.Text = $"{state.GridSize.Columns} × {state.GridSize.Rows}";
        CursorPosition.Text = $"{state.Cursor.Column}, {state.Cursor.Row}";
        ScreenModes.Text = $"{state.ActiveScreen} · {state.InputModes} · Kitty {state.KittyKeyboardFlags} · Hold {(state.RenderHold ? "on" : "off")}";
        RowPreview.Text = View.ReadViewportRow(2);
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
