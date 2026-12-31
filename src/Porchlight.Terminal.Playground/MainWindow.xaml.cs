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
    private (TerminalView View, Specimen Source, bool Faulted)? otherKitty;
    private LocalShellSession? shell;
    private readonly DispatcherTimer diagnostics = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool switching, closing, faulted, showRows;
    private ITerminalViewBinding SpecimenStream => specimen!.Binding;
    private bool LiveSpecimen => !faulted && specimen is not null && view.State.Phase == TerminalPhase.Live;
    private bool CanScroll => !faulted && view.State.Phase is TerminalPhase.Live or TerminalPhase.Ended;
    private readonly Queue<byte[]> chunks = new();
    private int run;

    public MainWindow()
    {
        InitializeComponent();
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
            otherKitty?.View.Dispose();
        };
        Mount();
        Feed();
    }

    private static async Task StopShell(LocalShellSession session)
    {
        await session.DisposeAsync();
        // A failed launch or stream is local to this view. A failed reap means
        // the host cannot report a clean process exit, even after switching views.
        if ((await session.Completion).ReapFailed) Environment.ExitCode = 1;
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (shell is null) return;
        args.Cancel = true;
        if (closing) return;
        closing = true;
        diagnostics.Stop();
        await StopShell(shell);
        // Leave the first Closing callback even if the child has already exited.
        await Task.Yield();
        view.Dispose();
        shell = null;
        Close();
    }

    private enum Sample { Repaint, Appearance, Unicode, Snapshot, Cold, Kitty, Shell, Probe, KeyboardProbe }

    private async void SelectSource(Sample sample)
    {
        if (switching || closing) return;
        if (shell is not null)
        {
            switching = true;
            diagnostics.Stop();
            await StopShell(shell);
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
    private void StartKeyboardProbe(object sender, RoutedEventArgs args) => SelectSource(Sample.KeyboardProbe);
    private void StartIncremental(object sender, RoutedEventArgs args) => SelectSource(Sample.Snapshot);
    private void StartCold(object sender, RoutedEventArgs args) => SelectSource(Sample.Cold);
    private void StartSpecimen(object sender, RoutedEventArgs args) => SelectSource(Sample.Repaint);
    private void StartAppearance(object sender, RoutedEventArgs args) => SelectSource(Sample.Appearance);
    private void StartUnicode(object sender, RoutedEventArgs args) => SelectSource(Sample.Unicode);
    private void StartKitty(object sender, RoutedEventArgs args) => SelectSource(Sample.Kitty);

    private void Observe(TerminalView terminal)
    {
        AutomationProperties.SetAutomationId(terminal, "TerminalViewport");
        AutomationProperties.SetName(terminal, "Terminal viewport");
        terminal.Faulted += (_, _) =>
        {
            if (terminal == view) MarkFaulted();
            else if (otherKitty is { } other && terminal == other.View)
                otherKitty = (terminal, other.Source, true);
        };
        terminal.StateChanged += RefreshIfCurrent;
        terminal.FrameCommitted += RefreshIfCurrent;
        terminal.PresentationFailed += (_, e) => { if (terminal == view && !faulted) Phase.Text = e.Message; };

        void RefreshIfCurrent(object? sender, EventArgs args)
        {
            if (terminal == view) Refresh();
        }
    }

    private void Mount(Sample sample = Sample.Repaint)
    {
        view?.Dispose();
        otherKitty?.View.Dispose();
        otherKitty = null;
        Host.Children.Clear();
        chunks.Clear();
        specimen = null;
        faulted = false;
        showRows = sample != Sample.Shell;
        FirstRow.Text = RowPreview.Text = "";
        bool keyProbe = sample == Sample.KeyboardProbe;
        bool local = keyProbe || sample is Sample.Shell or Sample.Probe;
        ToggleCover.Visibility = keyProbe ? Visibility.Visible : Visibility.Collapsed;
        ToggleCover.Content = "Cover";
        CloseShell.IsEnabled = local;
        ToggleHidden.IsEnabled = !local; // Do not collapse the panel during the initial measurement.
        NextChunk.IsEnabled = Release.IsEnabled = ExitAlt.IsEnabled = Alternate.IsEnabled = false;
        ToggleHidden.Content = "Hide terminal";
        bool kitty = sample == Sample.Kitty;
        KittyActions.Visibility = kitty ? Visibility.Visible : Visibility.Collapsed;
        SnapshotActions.Visibility = kitty || keyProbe ? Visibility.Collapsed : Visibility.Visible;
        view = new TerminalView();
        if (local || sample == Sample.Repaint) view.PasteRequested += PasteFromClipboard;
        if (local)
        {
            var current = view;
            current.StateChanged += WhenMeasured;
            void WhenMeasured(object? sender, EventArgs args)
            {
                if (closing || view != current || !current.State.IsMeasured) return;
                current.StateChanged -= WhenMeasured;
                (Func<string> Command, TerminalInputMode Mode) transport = sample switch
                {
                    Sample.Probe => (ShellCommand.Probe, TerminalInputMode.Vt),
                    Sample.KeyboardProbe => (ShellCommand.KeyboardProbe, TerminalInputMode.Win32WhenRequested),
                    _ => (ShellCommand.Interactive, TerminalInputMode.Win32WhenRequested)
                };
                shell = current.Connect(TerminalStreamKind.Empty, (state, binding) =>
                    new LocalShellSession(state.GridSize, binding, transport.Command, transport.Mode));
                ToggleHidden.IsEnabled = true;
                current.Focus(FocusState.Programmatic);
                diagnostics.Start();
            }
        }
        else if (sample == Sample.Unicode)
        {
            view.Appearance = new() { Font = new(SizeDip: 20) };
            specimen = OpenReadOnlySpecimen(view, Specimen.Unicode);
            // A focused view paints the solid block instead of the inactive outline.
            view.Loaded += (sender, _) => ((TerminalView)sender).Focus(FocusState.Programmatic);
        }
        else if (kitty)
        {
            specimen = OpenKitty(view, KittySpecimen.Red);
            // Ask a fresh surface to place the same ID before it has received any PNG.
            var second = new TerminalView { IsHidden = true };
            Observe(second);
            otherKitty = (second, OpenKitty(second, KittySpecimen.Redraw), false);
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
                specimen = current.Connect(TerminalStreamKind.Snapshot, (_, binding) => new Specimen(binding, TerminalInputMode.Disabled));
                PrepareSnapshot(sample == Sample.Cold);
            }
        }
        else
        {
            specimen = view.Connect(TerminalStreamKind.VtRepaint, (_, binding) => new Specimen(binding, TerminalInputMode.Vt));
            specimen.TrafficChanged += RefreshTraffic;
        }
        Observe(view);
        Host.Children.Add(view);
    }

    private static Specimen OpenReadOnlySpecimen(TerminalView terminal, ReadOnlySpan<byte> bytes)
    {
        var source = terminal.Connect(TerminalStreamKind.Empty, (_, binding) => new Specimen(binding, TerminalInputMode.Disabled));
        source.Binding.Write(bytes);
        return source;
    }

    private static Specimen OpenKitty(TerminalView terminal, ReadOnlySpan<byte> command)
    {
        var source = OpenReadOnlySpecimen(terminal, KittySpecimen.Markers);
        source.Binding.Write(command);
        return source;
    }

    private void WriteKitty(ReadOnlySpan<byte> command)
    {
        if (otherKitty is not null && LiveSpecimen) SpecimenStream.Write(command);
    }

    private void ClearKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Clear);
    private void RedrawKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Redraw);
    private void BlueKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Blue);
    private void DeleteKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Delete);

    private void SwitchKitty(object sender, RoutedEventArgs args)
    {
        if (otherKitty is not { } next) return;
        view.IsHidden = true;
        Host.Children.Clear();
        otherKitty = (view, specimen!, faulted);
        (view, specimen, faulted) = next;
        view.IsHidden = false;
        ToggleHidden.Content = "Hide terminal";
        Host.Children.Add(view);
        Refresh();
    }

    private void MarkFaulted()
    {
        faulted = true;
        Refresh();
    }

    private void ApplyToView(Action change)
    {
        if (faulted) return;
        try { change(); }
        // A worker can retire the stream before the UI receives Faulted.
        catch (InvalidOperationException) when (shell is not null) { MarkFaulted(); }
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
        var counters = shell?.Telemetry;
        long keyboard = counters?.KeyboardBytes ?? specimen?.KeyboardBytes ?? 0;
        long paste = counters?.PasteBytes ?? specimen?.PasteBytes ?? 0;
        long replies = counters?.ReplyBytes ?? specimen?.ReplyBytes ?? 0;
        long focus = counters?.FocusBytes ?? specimen?.FocusBytes ?? 0;
        UserInput.Text = $"{keyboard + paste} bytes";
        Traffic.Text = $"Keyboard {keyboard} · Paste {paste} · Replies {replies}";
        FocusTraffic.Text = $"Focus {focus}";
        if (shell is not null && counters is { } info)
        {
            ProtocolReplies.Text = info.LastReplyBytes == 0 ? "" : $"{info.LastReplyBytes} byte reply";
            Progress.Text = $"ConPTY {info.LastGridSize.Columns} × {info.LastGridSize.Rows} · {info.ResizeCount} resizes";
            if (shell.Completion.IsCompletedSuccessfully)
            {
                diagnostics.Stop();
                var exit = shell.Completion.Result;
                Progress.Text = exit.Error?.Message ?? $"{exit.Kind} {exit.ExitCode}";
            }
        }
        else
        {
            ProtocolReplies.Text = specimen?.Replies.ToString().Replace("\u001b", "ESC") ?? "";
        }
    }

    private void ToggleCoverage(object sender, RoutedEventArgs args)
    {
        view.IsInputEnabled = !view.IsInputEnabled;
        ToggleCover.Content = view.IsInputEnabled ? "Cover" : "Uncover";
        Refresh();
    }

    private void ToggleVisibility(object sender, RoutedEventArgs args)
    {
        view.IsHidden = !view.IsHidden;
        ToggleHidden.Content = view.IsHidden ? "Show terminal" : "Hide terminal";
        if (LiveSpecimen && view.IsHidden && !view.State.RenderHold)
            SpecimenStream.Write("\x1b[6n"u8);
        Refresh();
    }

    private void Replay()
    {
        // Resetting the existing specimen also works while collapsed.
        if (!LiveSpecimen || specimen?.InputMode != TerminalInputMode.Vt)
            Mount();
        else
        {
            SpecimenStream.Reset();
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
        SpecimenStream.Write(text[..split]);
        SpecimenStream.Write(text[split..]);
        if (view.State.Phase == TerminalPhase.PrimingVt) SpecimenStream.CommitInitialVt();
    }

    private void ShowAppearance()
    {
        int columns = view.GridSize.Columns;
        Mount();
        view.Appearance = Specimen.Appearance(false);
        SpecimenStream.Write(Encoding.UTF8.GetBytes("\x1b[44m" + Specimen.History(columns, 180) + "\x1b[0mEND"));
        SpecimenStream.CommitInitialVt();
        view.ScrollToTop();
    }

    private void ChangeFont(object sender, RoutedEventArgs args)
    {
        var current = view.Appearance;
        ApplyToView(() => view.Appearance = current with
        {
            Font = current.Font.Family switch
            {
                null => new("Consolas", 19, 600),
                "Consolas" => new("Missing Porchlight Playground Font", 16, 500),
                _ => new()
            }
        });
    }

    private void ChangePalette(object sender, RoutedEventArgs args)
    {
        var current = view.Appearance;
        var light = Specimen.Appearance(true);
        var next = current.Background == light.Background ? Specimen.Appearance(false) : light;
        ApplyToView(() => view.Appearance = next with
        {
            Font = current.Font,
            DefaultCursorStyle = current.DefaultCursorStyle
        });
    }

    private void ChangeCursor(object sender, RoutedEventArgs args)
    {
        var style = (TerminalCursorStyle)(((int)view.Appearance.DefaultCursorStyle + 1) % 4);
        ApplyToView(() => view.Appearance = view.Appearance with { DefaultCursorStyle = style });
        if (LiveSpecimen) SpecimenStream.Write("\x1b[0 q"u8);
    }

    private void ToggleBar(object sender, RoutedEventArgs args) => view.ScrollbarVisibility =
        view.ScrollbarVisibility == TerminalScrollbarVisibility.Visible ? TerminalScrollbarVisibility.Hidden : TerminalScrollbarVisibility.Visible;

    private void ScrollTop(object sender, RoutedEventArgs args)
    {
        if (CanScroll) ApplyToView(view.ScrollToTop);
    }

    private void ScrollBottom(object sender, RoutedEventArgs args)
    {
        if (CanScroll) ApplyToView(view.ScrollToBottom);
    }

    private void ToggleAlternate(object sender, RoutedEventArgs args)
    {
        if (!LiveSpecimen || view.State.RenderHold) return;
        if (view.State.ActiveScreen == TerminalActiveScreen.Alternate) ExitAlternate(sender, args);
        else SpecimenStream.Write(Encoding.UTF8.GetBytes("\x1b[?1049h\x1b[H" + Specimen.History(view.GridSize.Columns, 3)));
    }

    private void PrepareSnapshot(bool cold)
    {
        var (snapshot, ready, live) = Specimen.Snapshot(view.GridSize, cold);
        int half = ready + (snapshot.Length - ready) / 2;
        chunks.Enqueue(snapshot[1..ready]);
        chunks.Enqueue(snapshot[ready..half]);
        chunks.Enqueue([.. snapshot.AsSpan(half), .. live]);
        SpecimenStream.Write(snapshot.AsSpan(0, 1));
        Refresh();
    }

    private void Deliver(object sender, RoutedEventArgs args)
    {
        if (chunks.TryDequeue(out var chunk)) SpecimenStream.Write(chunk);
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
        // A shell can echo sensitive input. Only inspect deterministic sources.
        RowPreview.Text = showRows && state.GridSize.Rows > 2 ? view.ReadViewportRow(2) : "";
        FirstRow.Text = showRows ? view.ReadViewportRow(0) : "";
        RefreshTraffic();
        ScrollTopButton.IsEnabled = ScrollBottomButton.IsEnabled = CanScroll;
        ChangeFontButton.IsEnabled = PaletteButton.IsEnabled = ChangeCursorButton.IsEnabled = !faulted;
        PasteSample.IsEnabled = !faulted && !view.IsHidden && view.IsInputEnabled && state.Phase == TerminalPhase.Live
            && (shell is not null || specimen?.InputMode == TerminalInputMode.Vt);
        SpecimenRun.Text = $"Run {run}";
        Phase.Text = faulted ? "Faulted" : state.Phase.ToString();
        if (shell is null) Progress.Text = $"{state.Restoration.SnapshotBytes} snapshot bytes · {state.Restoration.RestoredPrimaryRows} restored rows";
        Revisions.Text = $"State {state.Revision} · Presented {frame?.Revision.ToString() ?? "—"} · {(state.UsedFontFallback ? "Fallback" : "Requested font")}";
        ScrollInfo.Text = frame is { Scrollbar: var bar } ? $"Scroll {bar.Offset} / {bar.Maximum} · {bar.VisibleRows} visible" : "Not presented";
        NextChunk.IsEnabled = !faulted && chunks.Count > 0;
        Alternate.IsEnabled = Release.IsEnabled = LiveSpecimen;
        Release.Content = state.RenderHold ? "Release sync" : "Hold sync";
        ExitAlt.IsEnabled = Release.IsEnabled && !state.RenderHold && state.ActiveScreen == TerminalActiveScreen.Alternate;
    }
}
