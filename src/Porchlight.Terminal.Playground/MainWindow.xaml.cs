using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Terminal.WinUI;

namespace Porchlight.Terminal.Playground;

public sealed partial class MainWindow : Window
{
    private readonly byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TerminalSpecimen.vt"));
    private TerminalView view = null!;
    private readonly PlaygroundClipboard clipboard;
    private readonly PlaygroundPaste paste;
    private readonly PlaygroundHyperlinks links;
    private Specimen? specimen;
    private (TerminalView View, Specimen Source, bool Faulted)? otherView;
    private LocalShellSession? shell;
    private readonly DispatcherTimer diagnostics = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool switching, closing, faulted;
    private Sample currentSample;
    private ITerminalViewBinding SpecimenStream => specimen!.Binding;
    private bool LiveSpecimen => !faulted && specimen is not null && view.State.Phase == TerminalPhase.Live;
    private bool CanScroll(TerminalState state) => !faulted && state.Phase is TerminalPhase.Live or TerminalPhase.Ended;
    private bool CanClearSelection(TerminalState state) => CanScroll(state) && state.HasSelection;
    private bool CanInspectSelection(TerminalState state) => specimen is not null && CanClearSelection(state);
    private readonly Queue<byte[]> chunks = new();
    private int run;
    private int ctrlWheelBubbles;

    public MainWindow()
    {
        InitializeComponent();
        ImeSampleText.ItemsSource = ImeSpecimen.Samples;
        ImeSampleText.SelectedIndex = 0;
        ImeSampleText.SelectionChanged += (_, _) => SelectSource(Sample.Ime);
        clipboard = new(() => CurrentDestination, () => Osc52Enabled,
            WriteClipboard, Clipboard.Clear, status => CopyStatus.Text = status);
        paste = new(() => CurrentDestination, OpenClipboardText,
            show => PasteWarning.Visibility = show ? Visibility.Visible : Visibility.Collapsed);
        links = new(() => CurrentDestination, uri => Launcher.LaunchUriAsync(uri).AsTask(),
            status => LinkStatus.Text = status);
        Host.Loaded += (_, _) =>
        {
            var scale = Host.XamlRoot.RasterizationScale;
            AppWindow.ResizeClient(new((int)(850 * scale), (int)(630 * scale)));
        };
        // Ordinary routed subscription: reports consumed by the view never reach the host.
        Host.PointerWheelChanged += (_, e) =>
        {
            const VirtualKeyModifiers mask = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;
            if (!ReferenceEquals(e.OriginalSource, Host) && (e.KeyModifiers & mask) == VirtualKeyModifiers.Control)
                CtrlWheelBubbles.Text = $"Ctrl+wheel bubbled: {++ctrlWheelBubbles}";
        };
        diagnostics.Tick += (_, _) => RefreshTraffic();
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) paste.Dismiss(); };
        AppWindow.Closing += OnClosing;
        Closed += (_, _) =>
        {
            closing = true;
            diagnostics.Stop();
            view.Dispose();
            otherView?.View.Dispose();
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

    private enum Sample { Repaint, Appearance, Unicode, Osc52, Links, Selection, Mouse, Snapshot, Cold, Kitty, Ime, Shell, Probe, KeyboardProbe, MouseProbe, ImeProbe }

    private async void SelectSource(Sample sample)
    {
        if (switching || closing) return;
        paste.Dismiss();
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
    private void StartMouse(object sender, RoutedEventArgs args) => SelectSource(Sample.Mouse);
    private void StartMouseProbe(object sender, RoutedEventArgs args) => SelectSource(Sample.MouseProbe);
    private void StartIncremental(object sender, RoutedEventArgs args) => SelectSource(Sample.Snapshot);
    private void StartCold(object sender, RoutedEventArgs args) => SelectSource(Sample.Cold);
    private void StartSpecimen(object sender, RoutedEventArgs args) => SelectSource(Sample.Repaint);
    private void StartAppearance(object sender, RoutedEventArgs args) => SelectSource(Sample.Appearance);
    private void StartUnicode(object sender, RoutedEventArgs args) => SelectSource(Sample.Unicode);
    private void StartOsc52(object sender, RoutedEventArgs args) => SelectSource(Sample.Osc52);
    private void StartLinks(object sender, RoutedEventArgs args) => SelectSource(Sample.Links);
    private void StartIme(object sender, RoutedEventArgs args) => SelectSource(Sample.Ime);
    private void StartImeProbe(object sender, RoutedEventArgs args) => SelectSource(Sample.ImeProbe);
    private void StartKitty(object sender, RoutedEventArgs args) => SelectSource(Sample.Kitty);
    private void StartSelection(object sender, RoutedEventArgs args) => SelectSource(Sample.Selection);

    private void Observe(TerminalView terminal)
    {
        terminal.CopyOnSelection = CopyOnSelection.IsChecked == true;
        terminal.AllowOsc52ClipboardWrite = Osc52Enabled;
        terminal.ClipboardWriteRequested += clipboard.WriteRequested;
        terminal.PasteRequested += paste.PasteRequested;
        terminal.HyperlinkRequested += links.HyperlinkRequested;
        terminal.Unloaded += (_, _) => { if (terminal == view) paste.Dismiss(); };
        AutomationProperties.SetAutomationId(terminal, "TerminalViewport");
        AutomationProperties.SetName(terminal, "Terminal viewport");
        terminal.Faulted += (_, _) =>
        {
            if (terminal == view) MarkFaulted();
            else if (otherView is { } other && terminal == other.View)
                otherView = (terminal, other.Source, true);
        };
        terminal.StateChanged += (_, _) => { if (terminal == view) Refresh(); };
        terminal.FrameCommitted += (_, _) => { if (terminal == view) Refresh(frameCommitted: true); };
        terminal.PresentationFailed += (_, e) =>
        {
            if (terminal != view || faulted) return;
            Refresh();
            Phase.Text = e.Message;
        };
    }

    private void WhenMeasured(TerminalView terminal, Action<TerminalView> start)
    {
        terminal.StateChanged += OnMeasured;
        void OnMeasured(object? sender, EventArgs args)
        {
            if (closing || view != terminal || !terminal.State.IsMeasured) return;
            terminal.StateChanged -= OnMeasured;
            start(terminal);
        }
    }

    private void Mount(Sample sample = Sample.Repaint)
    {
        view?.Dispose();
        otherView?.View.Dispose();
        otherView = null;
        Host.Children.Clear();
        chunks.Clear();
        specimen = null;
        faulted = false;
        currentSample = sample;
        FirstRow.Text = RowPreview.Text = SelectedText.Text = PanelFit.Text = LinkStatus.Text = "";
        ctrlWheelBubbles = 0;
        CtrlWheelBubbles.Text = "Ctrl+wheel bubbled: 0";
        bool keyProbe = sample == Sample.KeyboardProbe;
        (Func<string> Command, TerminalInputMode Mode)? transport = sample switch
        {
            Sample.Shell => (ShellCommand.Interactive, TerminalInputMode.Win32WhenRequested),
            Sample.Probe => (ShellCommand.Probe, TerminalInputMode.Vt),
            Sample.ImeProbe => (ShellCommand.CompositionProbe, TerminalInputMode.Win32WhenRequested),
            Sample.KeyboardProbe => (ShellCommand.KeyboardProbe, TerminalInputMode.Win32WhenRequested),
            Sample.MouseProbe => (ShellCommand.InteractiveMouseProbe, TerminalInputMode.Vt),
            _ => null
        };
        bool local = transport.HasValue;
        InspectSelectionButton.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        InspectSelectionButton.IsEnabled = ClearSelectionButton.IsEnabled = false;
        FullScreenButton.Visibility = sample == Sample.Selection ? Visibility.Visible : Visibility.Collapsed;
        FullScreenButton.IsEnabled = false;
        bool ime = sample == Sample.Ime;
        ToggleCover.Visibility = keyProbe || ime ? Visibility.Visible : Visibility.Collapsed;
        ToggleCover.Content = "Cover";
        CloseShell.IsEnabled = local;
        ToggleHidden.IsEnabled = !local; // Do not collapse the panel during the initial measurement.
        NextChunk.IsEnabled = Release.IsEnabled = ExitAlt.IsEnabled = Alternate.IsEnabled = false;
        ToggleHidden.Content = "Hide terminal";
        bool kitty = sample == Sample.Kitty;
        KittyActions.Visibility = kitty ? Visibility.Visible : Visibility.Collapsed;
        MouseActions.Visibility = sample == Sample.Mouse ? Visibility.Visible : Visibility.Collapsed;
        ImeSibling.Text = "";
        ImeActions.Visibility = ImeTools.Visibility = ime ? Visibility.Visible : Visibility.Collapsed;
        MouseTools.Visibility = ime ? Visibility.Collapsed : Visibility.Visible;
        SnapshotActions.Visibility = kitty || ime || keyProbe || sample == Sample.Mouse ? Visibility.Collapsed : Visibility.Visible;
        view = new TerminalView();
        CopyStatus.Text = "";
        if (transport is { } console)
        {
            WhenMeasured(view, current =>
            {
                shell = current.Connect(TerminalStreamKind.Empty, (state, binding) =>
                    new LocalShellSession(state.GridSize, binding, console.Command, console.Mode));
                ToggleHidden.IsEnabled = true;
                current.Focus(FocusState.Programmatic);
                diagnostics.Start();
            });
        }
        else if (sample == Sample.Mouse)
        {
            WhenMeasured(view, current =>
            {
                specimen = current.Connect(TerminalStreamKind.Empty, (_, binding) => new Specimen(binding, TerminalInputMode.Vt));
                specimen.TrafficChanged += () => RefreshTraffic();
                SpecimenStream.Write(MouseSpecimen.Start(current.GridSize.Columns));
            });
        }
        else if (sample == Sample.Links) specimen = OpenReadOnlySpecimen(view, Specimen.Links);
        else if (sample == Sample.Osc52)
        {
            specimen = view.Connect(TerminalStreamKind.Empty, (_, binding) => new Specimen(binding, TerminalInputMode.Vt));
            specimen.TrafficChanged += () => RefreshTraffic();
            specimen.StartOsc52();
            view.Loaded += (sender, _) => ((TerminalView)sender).Focus(FocusState.Programmatic);
        }
        else if (sample == Sample.Selection)
        {
            WhenMeasured(view, current =>
            {
                specimen = OpenReadOnlySpecimen(current, Specimen.Selection(current.GridSize.Columns));
                current.ScrollToTop();
            });
        }
        else if (sample == Sample.Unicode)
        {
            view.Appearance = new() { Font = new(SizeDip: 20) };
            specimen = OpenReadOnlySpecimen(view, Specimen.Unicode);
            // A focused view paints the solid block instead of the inactive outline.
            view.Loaded += (sender, _) => ((TerminalView)sender).Focus(FocusState.Programmatic);
        }
        else if (kitty || ime)
        {
            specimen = ime ? OpenIme(view, ImeSpecimen.Repeated((string)ImeSampleText.SelectedItem)) : OpenKitty(view, KittySpecimen.Red);
            var second = new TerminalView { IsHidden = true };
            Observe(second);
            otherView = (second, ime ? OpenIme(second, ImeSpecimen.Korean()) : OpenKitty(second, KittySpecimen.Redraw), false);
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
            specimen.TrafficChanged += () => RefreshTraffic();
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

    private void WriteMouse(ReadOnlySpan<byte> command)
    {
        if (currentSample == Sample.Mouse && LiveSpecimen) SpecimenStream.Write(command);
    }

    private void EnableHover(object sender, RoutedEventArgs args) => WriteMouse(MouseSpecimen.Hover);
    private void EnableAlternateScroll(object sender, RoutedEventArgs args) => WriteMouse(MouseSpecimen.AlternateScroll);
    private void EnableApplicationScroll(object sender, RoutedEventArgs args) => WriteMouse(MouseSpecimen.ApplicationScroll);
    private void DisableAlternateScroll(object sender, RoutedEventArgs args) => WriteMouse(MouseSpecimen.ScrollOff);

    private Specimen OpenIme(TerminalView terminal, ImeSpecimen sample)
    {
        var source = terminal.Connect(TerminalStreamKind.Empty, (_, binding) => new Specimen(binding, TerminalInputMode.Vt));
        source.TrafficChanged += () => { if (terminal == view) RefreshTraffic(); };
        source.StartIme(sample);
        return source;
    }

    private void ToggleImeCursor(object sender, RoutedEventArgs args)
    {
        if (currentSample == Sample.Ime && LiveSpecimen)
            SpecimenStream.Write(view.State.Cursor.IsVisible ? "\x1b[?25l"u8 : "\x1b[?25h"u8);
    }

    private void ResetIme(object sender, RoutedEventArgs args)
    {
        if (currentSample == Sample.Ime && LiveSpecimen) SpecimenStream.Reset();
    }

    private async void SplitRis(object sender, RoutedEventArgs args)
    {
        if (currentSample != Sample.Ime || !LiveSpecimen) return;
        ImeTools.IsHitTestVisible = false;
        try { await specimen!.SplitRisAsync(); }
        finally { ImeTools.IsHitTestVisible = true; }
    }

    private void RightEdge(object sender, RoutedEventArgs args)
    {
        if (currentSample != Sample.Ime || !LiveSpecimen) return;
        SpecimenStream.Write(ImeSpecimen.RightEdge);
        view.Focus(FocusState.Programmatic);
    }

    private void WriteKitty(ReadOnlySpan<byte> command)
    {
        if (currentSample == Sample.Kitty && LiveSpecimen) SpecimenStream.Write(command);
    }

    private void ClearKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Clear);
    private void RedrawKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Redraw);
    private void BlueKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Blue);
    private void DeleteKitty(object sender, RoutedEventArgs args) => WriteKitty(KittySpecimen.Delete);

    private void SwitchView(object sender, RoutedEventArgs args)
    {
        if (otherView is not { } next) return;
        view.IsHidden = true;
        Host.Children.Clear();
        otherView = (view, specimen!, faulted);
        (view, specimen, faulted) = next;
        view.IsHidden = false;
        CopyStatus.Text = "";
        ToggleHidden.Content = "Hide terminal";
        ToggleCover.Content = view.IsInputEnabled ? "Cover" : "Uncover";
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

    private TerminalView? CurrentDestination => !closing && !switching && !faulted && !view.IsHidden && view.IsInputEnabled
        ? view : null;

    private void ChangeCopyOnSelection(object sender, RoutedEventArgs args)
    {
        view.CopyOnSelection = CopyOnSelection.IsChecked == true;
        if (otherView is { } other) other.View.CopyOnSelection = view.CopyOnSelection;
    }

    private bool Osc52Enabled => AllowOsc52.IsChecked == true;
    private void ChangeOsc52(object sender, RoutedEventArgs args) => view.AllowOsc52ClipboardWrite = Osc52Enabled;

    private static void WriteClipboard(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
    }

    private static ClipboardTextReader? OpenClipboardText()
    {
        var data = Clipboard.GetContent();
        return data.Contains(StandardDataFormats.Text) ? () => data.GetTextAsync().AsTask() : null;
    }

    private void PasteFixedText(object sender, RoutedEventArgs args)
    {
        if (CurrentDestination is not { } destination) return;
        string sample = ReferenceEquals(sender, UnsafePasteSample) ? Specimen.UnsafePaste : "Porchlight";
        paste.PasteSample(destination, destination.TryPaste, sample);
    }

    private void PasteAnyway(object sender, RoutedEventArgs args) => paste.Confirm();
    private void DismissPaste(object sender, RoutedEventArgs args) => paste.Dismiss();

    private void RefreshTraffic(TerminalRestoreProgress? restoration = null)
    {
        var counters = shell?.Telemetry;
        long keyboard = counters?.KeyboardBytes ?? specimen?.KeyboardBytes ?? 0;
        long paste = counters?.PasteBytes ?? specimen?.PasteBytes ?? 0;
        long replies = counters?.ReplyBytes ?? specimen?.ReplyBytes ?? 0;
        long focus = counters?.FocusBytes ?? specimen?.FocusBytes ?? 0;
        long pointer = counters?.PointerBytes ?? specimen?.PointerBytes ?? 0;
        UserInput.Text = $"{keyboard + paste + pointer} bytes";
        Traffic.Text = $"Keyboard {keyboard} · Paste {paste} · Replies {replies}";
        FocusTraffic.Text = $"Focus {focus}";
        PointerTraffic.Text = $"Pointer {pointer}";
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
            if (currentSample == Sample.Ime) Progress.Text = specimen?.ImeStatus ?? "";
            else if (currentSample == Sample.Mouse) Progress.Text = $"Last pointer: {specimen?.LastPointerReport}";
            else if (restoration is { } snapshot)
                Progress.Text = $"{snapshot.SnapshotBytes} snapshot bytes · {snapshot.RestoredPrimaryRows} restored rows";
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
        if (currentSample != Sample.Repaint || !LiveSpecimen)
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
        if (CanScroll(view.State)) ApplyToView(view.ScrollToTop);
    }

    private void ScrollBottom(object sender, RoutedEventArgs args)
    {
        if (CanScroll(view.State)) ApplyToView(view.ScrollToBottom);
    }

    private void ClearSelection(object sender, RoutedEventArgs args)
    {
        if (CanClearSelection(view.State)) ApplyToView(view.ClearSelection);
    }

    private void InspectSelection(object sender, object args)
    {
        // Require positive specimen ownership, even after a ConPTY child exits.
        SelectedText.Text = CanInspectSelection(view.State) ? view.ReadSelectedText() : "";
    }

    private void ForgetSelection(object sender, object args) => SelectedText.Text = "";

    private bool CanEnterFullScreen(TerminalState state) => currentSample == Sample.Selection && !faulted &&
        !view.IsHidden && !state.RenderHold && state.ActiveScreen == TerminalActiveScreen.Primary && view.PresentedState is not null;

    private void ToggleFullScreen(object sender, RoutedEventArgs args)
    {
        // Keep the same mounted panel flush with both monitor edges. Move the
        // diagnostics to a side column so they never intercept an edge drag.
        bool full = AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
        if (full && !CanEnterFullScreen(view.State)) return;
        PanelFit.Text = "";
        AppWindow.SetPresenter(full ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        Layout.Padding = new(full ? 0 : 16);
        Layout.RowSpacing = full ? 0 : 8;
        foreach (var child in Layout.Children)
            if (child != Host && child != SelectionTools) child.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(SelectionTools, full ? 1 : 0);
        Grid.SetRow(SelectionTools, full ? 3 : 6);
        SelectionTools.Orientation = full ? Orientation.Vertical : Orientation.Horizontal;
        SelectionTools.Width = full ? 180 : double.NaN; // Changing status text must not resize the grid during a drag.
        SelectionSample.Visibility = InputTools.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        FullScreenButton.Content = full ? "Windowed" : "Full screen";
        FullScreenFontSize.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        if (full) FullScreenFontSize.Value = view.Appearance.Font.SizeDip;
    }

    private void ChangeFullScreenFontSize(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!double.IsFinite(args.NewValue)) return;
        var current = view.Appearance;
        var font = current.Font with { SizeDip = (float)args.NewValue };
        ApplyToView(() => view.Appearance = current with { Font = font });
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

    private void Refresh(bool frameCommitted = false)
    {
        var state = view.State;
        var frame = view.PresentedState;
        GridSize.Text = $"{state.GridSize.Columns} × {state.GridSize.Rows}";
        CellSize.Text = $"{state.CellSize.WidthPx} × {state.CellSize.HeightPx} px";
        CursorPosition.Text = $"{state.Cursor.Column}, {state.Cursor.Row}";
        ScreenModes.Text = $"{state.ActiveScreen} · {state.InputModes} · Kitty {state.KittyKeyboardFlags} · Hold {(state.RenderHold ? "on" : "off")}";
        // Never copy shell input or mouse receipts into diagnostics, even after reflow or exit.
        bool preview = currentSample is not (Sample.Shell or Sample.MouseProbe);
        RowPreview.Text = preview && state.GridSize.Rows > 2 ? view.ReadViewportRow(2) : "";
        var firstRow = currentSample == Sample.Shell ? "" : view.ReadViewportRow(0);
        FirstRow.Text = preview || firstRow is "SGR MOUSE READY" or "MOUSE DONE" ? firstRow : "";
        RefreshTraffic(state.Restoration);
        ScrollTopButton.IsEnabled = ScrollBottomButton.IsEnabled = CanScroll(state);
        SelectionStatus.Text = state.HasSelection ? "Selection: yes" : "Selection: no";
        ClearSelectionButton.IsEnabled = CanClearSelection(state);
        InspectSelectionButton.IsEnabled = CanInspectSelection(state);
        if (currentSample == Sample.Selection)
        {
            bool full = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
            FullScreenButton.IsEnabled = full || CanEnterFullScreen(state);
            if (!full || frame is not { } presented) PanelFit.Text = "";
            else if (frameCommitted)
            {
                // A resize can change the client height before its grid is presented.
                var tail = AppWindow.ClientSize.Height - presented.GridSize.Rows * presented.CellSize.HeightPx;
                PanelFit.Text = tail >= 0 && tail < presented.CellSize.HeightPx ? $"{tail} px below grid\nScroll {presented.Scrollbar.Offset}" : "";
            }
        }
        ChangeFontButton.IsEnabled = PaletteButton.IsEnabled = ChangeCursorButton.IsEnabled = !faulted;
        PasteSample.IsEnabled = UnsafePasteSample.IsEnabled = CurrentDestination is not null && state.Phase == TerminalPhase.Live
            && (shell is not null || specimen?.InputMode == TerminalInputMode.Vt);
        paste.Refresh(PasteSample.IsEnabled);
        SpecimenRun.Text = $"Run {run}";
        Phase.Text = faulted ? "Faulted" : state.Phase.ToString();
        Revisions.Text = $"State {state.Revision} · Presented {frame?.Revision.ToString() ?? "—"} · {(state.UsedFontFallback ? "Fallback" : "Requested font")}";
        ScrollInfo.Text = frame is { Scrollbar: var bar } ? $"Scroll {bar.Offset} / {bar.Maximum} · {bar.VisibleRows} visible" : "Not presented";
        NextChunk.IsEnabled = !faulted && chunks.Count > 0;
        bool liveSpecimen = !faulted && specimen is not null && state.Phase == TerminalPhase.Live;
        MouseHover.IsEnabled = liveSpecimen && state.ActiveScreen == TerminalActiveScreen.Primary;
        Alternate.IsEnabled = Release.IsEnabled = liveSpecimen && currentSample != Sample.Mouse;
        Release.Content = ImeSync.Content = state.RenderHold ? "Release sync" : "Hold sync";
        ImeCursor.Content = state.Cursor.IsVisible ? "Hide cursor" : "Show cursor";
        ExitAlt.IsEnabled = Release.IsEnabled && !state.RenderHold && state.ActiveScreen == TerminalActiveScreen.Alternate;
    }
}
