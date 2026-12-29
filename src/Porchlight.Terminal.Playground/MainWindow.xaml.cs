using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

public sealed partial class MainWindow : Window
{
    private readonly byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TerminalSpecimen.vt"));
    private TerminalView view = null!;
    private Specimen? specimen;
    private LocalShellSession? shell;
    private readonly DispatcherTimer diagnostics = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool switching, closing, finalClose;
    private ITerminalViewBinding Stream => specimen!.Binding;
    private bool LiveSpecimen => specimen is not null && view.State.Phase == TerminalPhase.Live;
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
        diagnostics.Tick += (_, _) => RefreshTraffic();
        AppWindow.Closing += OnClosing;
        Closed += (_, _) =>
        {
            closing = true;
            diagnostics.Stop();
            view.Dispose();
        };
        Mount();
        Feed();
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (finalClose || shell is null) return;
        args.Cancel = true;
        if (closing) return;
        closing = true;
        diagnostics.Stop();
        await shell.DisposeAsync();
        // Leave the first Closing callback even if the child has already exited.
        await Task.Yield();
        view.Dispose();
        finalClose = true;
        Close();
    }

    private enum Sample { Repaint, Appearance, Snapshot, Cold, Shell, Probe }

    private async void SelectSource(Sample sample)
    {
        if (switching || closing) return;
        if (shell is not null)
        {
            switching = true;
            diagnostics.Stop();
            await shell.DisposeAsync();
            switching = false;
            if (closing) return;
            shell = null;
        }
        if (sample == Sample.Repaint) Replay();
        else if (sample == Sample.Appearance) ShowAppearance();
        else Mount(sample);
    }

    private void StartShell(object sender, RoutedEventArgs args) => SelectSource(Sample.Shell);
    private void StartProbe(object sender, RoutedEventArgs args) => SelectSource(Sample.Probe);
    private void StartIncremental(object sender, RoutedEventArgs args) => SelectSource(Sample.Snapshot);
    private void StartCold(object sender, RoutedEventArgs args) => SelectSource(Sample.Cold);
    private void StartSpecimen(object sender, RoutedEventArgs args) => SelectSource(Sample.Repaint);
    private void StartAppearance(object sender, RoutedEventArgs args) => SelectSource(Sample.Appearance);

    private void ConnectShell(TerminalView current, Sample sample)
    {
        if (closing || view != current) return;
        current.UpdateLayout();
        if (!current.State.IsMeasured)
        {
            current.StateChanged += WhenMeasured;
            return;
        }
        Func<string> command = sample == Sample.Probe ? ShellCommand.Probe : ShellCommand.Interactive;
        shell = current.Connect(TerminalStreamKind.Empty, (state, binding) =>
            new LocalShellSession(state.GridSize, binding, command));
        ToggleHidden.IsEnabled = true;
        current.Focus(FocusState.Programmatic);
        diagnostics.Start();
        Refresh();

        void WhenMeasured(object? sender, EventArgs args)
        {
            current.StateChanged -= WhenMeasured;
            ConnectShell(current, sample);
        }
    }

    private void Mount(Sample sample = Sample.Repaint)
    {
        view?.Dispose();
        Host.Children.Clear();
        chunks.Clear();
        specimen = null;
        bool local = sample is Sample.Shell or Sample.Probe;
        CloseShell.IsEnabled = local;
        ToggleHidden.IsEnabled = !local; // Do not collapse the panel during the initial measurement.
        NextChunk.IsEnabled = Release.IsEnabled = ExitAlt.IsEnabled = Alternate.IsEnabled = false;
        font = 0;
        light = false;
        ToggleHidden.Content = "Hide terminal";
        view = new TerminalView { IsWindowActive = active };
        AutomationProperties.SetAutomationId(view, "TerminalViewport");
        AutomationProperties.SetName(view, "Terminal viewport");
        if (local || sample == Sample.Repaint)
        {
            view.InputMode = TerminalInputMode.Vt;
            view.PasteRequested += PasteFromClipboard;
        }
        if (local)
        {
            var current = view;
            // Loaded on the control can precede Loaded on its SwapChainPanel.
            current.Loaded += Loaded;
            void Loaded(object sender, RoutedEventArgs args)
            {
                current.Loaded -= Loaded;
                current.DispatcherQueue.TryEnqueue(() => ConnectShell(current, sample));
            }
        }
        else if (sample != Sample.Repaint)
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
        var stats = shell?.Telemetry;
        long keyboard = stats?.KeyboardBytes ?? specimen?.KeyboardBytes ?? 0;
        long paste = stats?.PasteBytes ?? specimen?.PasteBytes ?? 0;
        long replies = stats?.ReplyBytes ?? specimen?.ReplyBytes ?? 0;
        UserInput.Text = $"{keyboard + paste} bytes";
        Traffic.Text = $"Keyboard {keyboard} · Paste {paste} · Replies {replies}";
        ProtocolReplies.Text = stats?.LastReply ?? specimen?.Replies.ToString().Replace("\u001b", "ESC") ?? "";
        if (shell is not null && stats is { } info)
        {
            Progress.Text = $"ConPTY {info.LastGridSize.Columns} × {info.LastGridSize.Rows} · {info.ResizeCount} resizes";
            if (shell.Completion.IsCompletedSuccessfully)
            {
                diagnostics.Stop();
                var exit = shell.Completion.Result;
                Progress.Text = exit.Error?.Message ?? $"{exit.Kind} {exit.ExitCode}";
            }
        }
    }

    private void ToggleVisibility(object sender, RoutedEventArgs args)
    {
        view.IsHidden = !view.IsHidden;
        ToggleHidden.Content = view.IsHidden ? "Show terminal" : "Hide terminal";
        if (LiveSpecimen && view.IsHidden && !view.State.RenderHold)
            Stream.Write("\x1b[6n"u8);
        Refresh();
    }

    private void Replay()
    {
        // Resetting the existing specimen also works while collapsed.
        if (specimen is null || view.State.Restoration.SnapshotBytes != 0 || view.State.Phase != TerminalPhase.Live)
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
        specimen!.Replies.Clear();
        ReadOnlySpan<byte> text = bytes;
        int split = text.IndexOf("界"u8) + 1;
        Stream.Write(text[..split]);
        Stream.Write(text[split..]);
        if (view.State.Phase == TerminalPhase.PrimingVt) Stream.CommitInitialVt();
    }

    private void ShowAppearance()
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
        if (LiveSpecimen) Stream.Write("\x1b[0 q"u8);
    }

    private void ToggleBar(object sender, RoutedEventArgs args) => view.ScrollbarVisibility =
        view.ScrollbarVisibility == TerminalScrollbarVisibility.Visible ? TerminalScrollbarVisibility.Hidden : TerminalScrollbarVisibility.Visible;

    private void ScrollTop(object sender, RoutedEventArgs args)
    {
        if (view.State.Phase is TerminalPhase.Live or TerminalPhase.Ended) view.ScrollToTop();
    }

    private void ScrollBottom(object sender, RoutedEventArgs args)
    {
        if (view.State.Phase is TerminalPhase.Live or TerminalPhase.Ended) view.ScrollToBottom();
    }

    private void ToggleAlternate(object sender, RoutedEventArgs args)
    {
        if (!LiveSpecimen || view.State.RenderHold) return;
        if (view.State.ActiveScreen == TerminalActiveScreen.Alternate) ExitAlternate(sender, args);
        else Stream.Write(Encoding.UTF8.GetBytes("\x1b[?1049h\x1b[H" + Specimen.History(view.GridSize.Columns, 3)));
    }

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
        specimen?.Binding.Write(view.State.RenderHold ? "\x1b[?2026l"u8 : "\x1b[?2026h"u8);
    private void ExitAlternate(object sender, RoutedEventArgs args) => specimen?.Binding.Write("\x1b[?1049l"u8);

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
        RefreshTraffic();
        PasteSample.IsEnabled = view.InputMode != TerminalInputMode.Disabled && !view.IsHidden && state.Phase == TerminalPhase.Live;
        SpecimenRun.Text = $"Run {run}";
        Phase.Text = state.Phase.ToString();
        if (shell is null) Progress.Text = $"{state.Restoration.SnapshotBytes} snapshot bytes · {state.Restoration.RestoredPrimaryRows} restored rows";
        Revisions.Text = $"State {state.Revision} · Presented {frame?.Revision.ToString() ?? "—"} · {(state.UsedFontFallback ? "Fallback" : "Requested font")}";
        ScrollInfo.Text = frame is { Scrollbar: var bar } ? $"Scroll {bar.Offset} / {bar.Maximum} · {bar.VisibleRows} visible" : "Not presented";
        NextChunk.IsEnabled = chunks.Count > 0;
        Alternate.IsEnabled = Release.IsEnabled = LiveSpecimen;
        Release.Content = state.RenderHold ? "Release sync" : "Hold sync";
        ExitAlt.IsEnabled = Release.IsEnabled && !state.RenderHold && state.ActiveScreen == TerminalActiveScreen.Alternate;
    }
}
