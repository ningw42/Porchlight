using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

public sealed partial class MainWindow : Window
{
    private readonly byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TerminalSpecimen.vt"));
    private TerminalView view = null!;
    private Specimen specimen = null!;
    private ITerminalViewBinding Stream => specimen.Binding;
    private readonly Queue<byte[]> chunks = new();
    private bool active, light;
    private int run, font;

    public MainWindow()
    {
        InitializeComponent();
        Activated += (_, e) => view.IsWindowActive = active = e.WindowActivationState != WindowActivationState.Deactivated;
        Host.Loaded += (_, _) =>
        {
            var scale = Host.XamlRoot.RasterizationScale;
            AppWindow.ResizeClient(new((int)(850 * scale), (int)(630 * scale)));
        };
        Closed += (_, _) => view.Dispose();
        Mount();
        Feed();
    }

    private enum Sample { Repaint, Snapshot, Cold }

    private void Mount(Sample sample = Sample.Repaint)
    {
        view?.Dispose();
        Host.Children.Clear();
        chunks.Clear();
        NextChunk.IsEnabled = Release.IsEnabled = ExitAlt.IsEnabled = false;
        font = 0;
        light = false;
        ToggleHidden.Content = "Hide terminal";
        view = new TerminalView { IsWindowActive = active };
        AutomationProperties.SetAutomationId(view, "TerminalViewport");
        AutomationProperties.SetName(view, "Terminal viewport");
        if (sample != Sample.Repaint)
        {
            // Claim after layout: a snapshot defers all grid changes from Begin until FINISH.
            view.Loaded += Prepare;
            void Prepare(object sender, RoutedEventArgs args)
            {
                var current = (TerminalView)sender;
                current.Loaded -= Prepare;
                if (current != view) return;
                current.UpdateLayout();
                specimen = current.Connect(TerminalStreamKind.Snapshot, (_, binding) => new Specimen(binding));
                PrepareSnapshot(sample == Sample.Cold);
            }
        }
        else
        {
            specimen = view.Connect(TerminalStreamKind.VtRepaint, (_, binding) => new Specimen(binding));
            specimen.InputSent += RefreshTraffic;
            view.InputMode = TerminalInputMode.Vt;
            view.PasteRequested += PasteFromClipboard;
        }
        view.StateChanged += (_, _) => Refresh();
        view.FrameCommitted += (_, _) => Refresh();
        view.PresentationFailed += (_, e) => Phase.Text = e.Message;
        Host.Children.Add(view);
    }

    private static async void PasteFromClipboard(object? sender, TerminalPasteRequestedEventArgs args)
    {
        string text;
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return;
            args.Handled = true;
            text = await data.GetTextAsync();
        }
        catch (Exception)
        {
            // The clipboard owner can disappear before the delayed read finishes.
            return;
        }
        args.TryPaste(text);
    }

    private void PasteFixedText(object sender, RoutedEventArgs args) => view.TryPaste("Porchlight");

    private void RefreshTraffic()
    {
        UserInput.Text = $"{specimen.KeyboardBytes + specimen.PasteBytes} bytes";
        Traffic.Text = $"Keyboard {specimen.KeyboardBytes} · Paste {specimen.PasteBytes} · Replies {specimen.ReplyBytes}";
    }

    private void ToggleVisibility(object sender, RoutedEventArgs args)
    {
        view.IsHidden = !view.IsHidden;
        ToggleHidden.Content = view.IsHidden ? "Show terminal" : "Hide terminal";
        if (view.IsHidden && view.State.Phase == TerminalPhase.Live && !view.State.RenderHold)
            Stream.Write("\x1b[6n"u8);
        Refresh();
    }

    private void Replay(object sender, RoutedEventArgs args)
    {
        // Resetting the existing specimen also works while collapsed.
        if (view.State.Restoration.SnapshotBytes != 0 || view.State.Phase != TerminalPhase.Live)
            Mount();
        else
        {
            Stream.Reset();
            font = 0;
            light = false;
            view.Appearance = new();
            view.ScrollbarVisibility = TerminalScrollbarVisibility.Visible;
        }
        Feed();
    }

    private void Feed()
    {
        run++;
        specimen.Replies.Clear();
        ReadOnlySpan<byte> text = bytes;
        int split = text.IndexOf("界"u8) + 1;
        Stream.Write(text[..split]);
        Stream.Write(text[split..]);
        if (view.State.Phase == TerminalPhase.PrimingVt) Stream.CommitInitialVt();
    }

    private void ShowAppearance(object sender, RoutedEventArgs args)
    {
        int columns = view.GridSize.Columns;
        Mount();
        view.Appearance = Specimen.Appearance(false);
        Stream.Write(Encoding.UTF8.GetBytes("\x1b[44m" + Specimen.History(columns, 180) + "\x1b[0mEND"));
        Stream.CommitInitialVt();
        view.ScrollToTop();
    }

    private void ChangeFont(object sender, RoutedEventArgs args)
    {
        font = (font + 1) % 3;
        view.Appearance = view.Appearance with
        {
            Font = font switch
            {
                1 => new("Consolas", 19, 600),
                2 => new("Missing Porchlight Playground Font", 16, 500),
                _ => new()
            }
        };
    }

    private void ChangePalette(object sender, RoutedEventArgs args)
    {
        light = !light;
        view.Appearance = Specimen.Appearance(light) with
        {
            Font = view.Appearance.Font,
            DefaultCursorStyle = view.Appearance.DefaultCursorStyle
        };
    }

    private void ChangeCursor(object sender, RoutedEventArgs args)
    {
        var style = (TerminalCursorStyle)(((int)view.Appearance.DefaultCursorStyle + 1) % 4);
        view.Appearance = view.Appearance with { DefaultCursorStyle = style };
        if (view.State.Phase == TerminalPhase.Live) Stream.Write("\x1b[0 q"u8);
    }

    private void ToggleBar(object sender, RoutedEventArgs args) => view.ScrollbarVisibility =
        view.ScrollbarVisibility == TerminalScrollbarVisibility.Visible ? TerminalScrollbarVisibility.Hidden : TerminalScrollbarVisibility.Visible;

    private void ScrollTop(object sender, RoutedEventArgs args)
    {
        if (view.State.Phase == TerminalPhase.Live) view.ScrollToTop();
    }

    private void ScrollBottom(object sender, RoutedEventArgs args)
    {
        if (view.State.Phase == TerminalPhase.Live) view.ScrollToBottom();
    }

    private void ToggleAlternate(object sender, RoutedEventArgs args)
    {
        if (view.State.Phase != TerminalPhase.Live || view.State.RenderHold) return;
        if (view.State.ActiveScreen == TerminalActiveScreen.Alternate) ExitAlternate(sender, args);
        else Stream.Write(Encoding.UTF8.GetBytes("\x1b[?1049h\x1b[H" + Specimen.History(view.GridSize.Columns, 3)));
    }

    private void StartIncremental(object sender, RoutedEventArgs args) => Mount(Sample.Snapshot);
    private void StartCold(object sender, RoutedEventArgs args) => Mount(Sample.Cold);

    private void PrepareSnapshot(bool cold)
    {
        var (snapshot, ready, live) = Specimen.Snapshot(view.GridSize, cold);
        int half = ready + (snapshot.Length - ready) / 2;
        chunks.Enqueue(snapshot[1..ready]);
        chunks.Enqueue(snapshot[ready..half]);
        chunks.Enqueue([.. snapshot.AsSpan(half), .. live]);
        Stream.Write(snapshot.AsSpan(0, 1));
        Refresh();
    }

    private void Deliver(object sender, RoutedEventArgs args)
    {
        if (chunks.TryDequeue(out var chunk)) Stream.Write(chunk);
        Refresh();
    }

    private void ToggleSync(object sender, RoutedEventArgs args) =>
        Stream.Write(view.State.RenderHold ? "\x1b[?2026l"u8 : "\x1b[?2026h"u8);
    private void ExitAlternate(object sender, RoutedEventArgs args) => Stream.Write("\x1b[?1049l"u8);

    private void Refresh()
    {
        var state = view.State;
        var frame = view.PresentedState;
        GridSize.Text = $"{state.GridSize.Columns} × {state.GridSize.Rows}";
        CellSize.Text = $"{state.CellSize.WidthPx} × {state.CellSize.HeightPx} px";
        CursorPosition.Text = $"{state.Cursor.Column}, {state.Cursor.Row}";
        ScreenModes.Text = $"{state.ActiveScreen} · {state.InputModes} · Kitty {state.KittyKeyboardFlags} · Hold {(state.RenderHold ? "on" : "off")}";
        RowPreview.Text = state.GridSize.Rows > 2 ? view.ReadViewportRow(2) : "";
        FirstRow.Text = view.ReadViewportRow(0);
        ProtocolReplies.Text = specimen.Replies.ToString().Replace("\u001b", "ESC");
        RefreshTraffic();
        PasteSample.IsEnabled = view.InputMode != TerminalInputMode.Disabled && !view.IsHidden && state.Phase == TerminalPhase.Live;
        SpecimenRun.Text = $"Run {run}";
        Phase.Text = state.Phase.ToString();
        Progress.Text = $"{state.Restoration.SnapshotBytes} snapshot bytes · {state.Restoration.RestoredPrimaryRows} restored rows";
        Revisions.Text = $"State {state.Revision} · Presented {frame?.Revision.ToString() ?? "—"} · {(state.UsedFontFallback ? "Fallback" : "Requested font")}";
        ScrollInfo.Text = frame is { Scrollbar: var bar } ? $"Scroll {bar.Offset} / {bar.Maximum} · {bar.VisibleRows} visible" : "Not presented";
        NextChunk.IsEnabled = chunks.Count > 0;
        Release.IsEnabled = state.Phase == TerminalPhase.Live;
        Release.Content = state.RenderHold ? "Release sync" : "Hold sync";
        ExitAlt.IsEnabled = state.Phase == TerminalPhase.Live && !state.RenderHold && state.ActiveScreen == TerminalActiveScreen.Alternate;
    }
}
