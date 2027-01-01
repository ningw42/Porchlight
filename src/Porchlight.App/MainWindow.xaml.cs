using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;
using Windows.Graphics;

namespace Porchlight.App;

public sealed partial class MainWindow : Window, WindowUI
{
    readonly WindowOperations operations;
    readonly CancellationTokenSource lifetime = new();
    readonly InAppNotificationChannel inApp;
    NotificationCenter? notifications;
    WindowSelection selection = null!;
    WindowShortcutHook? shortcutHook;
    readonly List<string> settingsWarnings = [];
    readonly AppTheme appTheme = new();
    LaunchOptions options = new();
    SettingsCoordinator? settingsCoordinator;
    internal ShortcutPreferences ShortcutPreferences { get; private set; } = null!;
    internal NotificationPreferences NotificationPreferences { get; private set; } = null!;
    internal AppearancePreferences AppearancePreferences { get; private set; } = null!;
    SettingsWindow? settingsWindow;
    PaneConnection? paneBeforeSettingsFocus;
    IMultiplexer? multiplexer;
    CatalogRefreshQueue? refreshes;
    MultiplexerSnapshot shown = MultiplexerSnapshot.Connecting(0);
    bool Connected => shown.Connection == ConnectionState.Connected;
    MachineSnapshot? SelectedMachine => selection?.Machine is { } machine ? shown.FindMachine(machine) : null;
    SpaceSnapshot? SelectedSpace => SelectedSpaceIn(shown);
    SpaceSnapshot? SelectedSpaceIn(MultiplexerSnapshot snapshot) => selection?.Space is { } space ? snapshot.FindSpace(space) : null;
    Task<SettingsStore>? loadingSettings;
    bool closing, mayClose, updatingSelection;
    enum StatusScope { Sidebar, Pane, Backstage }
    StatusScope statusScope;
    NoticeTransition.Show? windowNotice, displayedNotice;

    public MainWindow()
    {
        // Set the physical outer bounds before the first XAML layout can collapse the sidebar.
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int width = (int)Math.Round(area.Width * 0.8), height = (int)Math.Round(area.Height * 0.8);
        AppWindow.MoveAndResize(new RectInt32(
            area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));

        operations = new(this, roster, () => selection, () => notifications);
        InitializeComponent();
        inApp = new(NoticeHost, PaneHost, operations);
        TerminalArea.SizeChanged += (_, e) =>
            NoticeHost.Width = Math.Clamp(e.NewSize.Width - NoticeHost.Margin.Left - NoticeHost.Margin.Right, 0, 344);
        sidebarOpen = SidebarToggle.IsChecked == true;
        SidebarToggle.Checked += SidebarToggled;
        SidebarToggle.Unchecked += SidebarToggled;
        SidebarToggle.GettingFocus += (_, e) => typingBeforeToggle = e.FocusState != FocusState.Keyboard ? FocusedTerminalView() : null;
        SidebarToggle.LostFocus += (_, _) => typingBeforeToggle = null;
        SidebarToggle.PreviewKeyDown += (_, _) => typingBeforeToggle = null;
        SpacesMode.CaptureFocus = AgentsMode.CaptureFocus = CaptureFocusBeforeSegmentSelection;
        SidebarMode.SelectionChanged += SidebarModeChanged;
        SettingsButton.AutomationFocusRequested += () => paneBeforeSettingsFocus = FocusedTerminalView();
        SettingsButton.LosingFocus += (_, _) => paneBeforeSettingsFocus = null;
        // A physical press on the already-focused button is a new interaction, not that Invoke.
        SettingsButton.RegisterPropertyChangedCallback(Button.IsPressedProperty, (_, _) => paneBeforeSettingsFocus = null);
        terminalOptions.Changed += ApplyLiveTerminalOptions;
        ConfigureTitleBar();
        appTheme.Attach(this, SyncTerminalOptions);
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.PointerActivated) inApp.PreserveNoticePress();
            mainActive = e.WindowActivationState != WindowActivationState.Deactivated;
            terminalViewHost?.Activate(mainActive);
            cardView?.Activate(mainActive);
            SyncNotifications();
        };
        AppWindow.Changed += (_, _) => { if (settingsActive) SyncNotifications(); };
        AppWindow.Closing += async (_, e) =>
        {
            if (mayClose) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            shortcutHook?.Dispose();
            StopRefreshes();
            var stopNotifications = notifications?.DisposeAsync() ?? ValueTask.CompletedTask;
            var stop = multiplexer?.DisposeAsync() ?? ValueTask.CompletedTask;
            settingsWindow?.Close(); Controls(); lifetime.Cancel();
            var stopCard = RetireCardView();
            RequestTerminalView(null);
            foreach (var id in paneViewHosts.Keys.ToArray()) EvictPaneView(id);
            await Task.Yield(); // leave this synchronous cancellable event before calling Close
            var flush = FlushSettingsOnCloseAsync();
            await Task.WhenAll(retiringViews.Values.Append(stopCard));
            await stop;
            await stopNotifications;
            var flushError = await flush;
            if (flushError != null) await NotifySettingsSaveFailureAsync(flushError);
            mayClose = true; Close();
        };
        Closed += (_, _) => lifetime.Dispose();
        Controls();
    }

    internal void Initialize(IEnumerable<string> args)
    {
        Func<IMultiplexer> openMultiplexer;
        StorageRoot? storageRoot;
        ISystemNotificationChannel? system;
        try
        {
            var parsed = LaunchOptions.Parse(args);
            openMultiplexer = DesktopApp.ParseMultiplexer(parsed, parsed.BackendArguments);
            storageRoot = SettingsHost.Resolve(parsed);
            system = parsed.NoNotifications ? null : parsed.NotificationLog is { } path
                ? new RecordedNotificationChannel(path)
                : new WindowsNotificationChannel(DispatcherQueue, id => operations.ActivateNotice(id, fromBackground: true));
            options = parsed;
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowStatus($"Launch settings: {ex.Message} Correct the options and reopen Porchlight.");
            return;
        }

        if (options.Appearance.ImportedScheme == null && options.Appearance.ImportedFont != null)
            Title = "Porchlight · Windows Terminal font";

        var dispatcher = DispatcherQueue;
        multiplexer = openMultiplexer();
        notifications = NotificationCenter.Deferred(multiplexer, inApp, system, action => dispatcher.TryEnqueue(action.Invoke));
        SyncNotifications();
        DispatcherQueueHandler? handler = null;
        refreshes = new(drain => dispatcher.TryEnqueue(handler ??= drain.Invoke), RefreshSnapshot);
        selection = new(multiplexer, TimeProvider.System, refreshes.Post, options.Browse);
        var shortcuts = new WindowShortcuts(operations);
        shortcutHook = new(this, shortcuts);
        loadingSettings = LoadSettingsAsync(storageRoot, shortcuts);
        RefreshSnapshot();
        StartHyperlinkFixture();
    }

    partial void StartHyperlinkFixture();
    partial void DeferFixtureSettings(ref Task<SettingsStore> load);

    async Task<SettingsStore> LoadSettingsAsync(StorageRoot? storageRoot, WindowShortcuts shortcuts)
    {
        var warnings = new Progress<string>(AddSettingsWarning);
        var load = SettingsStore.OpenAsync(storageRoot, warnings);
        DeferFixtureSettings(ref load);
        var store = await load;
        if (closing) return store;
        var coordinator = new SettingsCoordinator(store, options.Appearance);
        notifications!.SetOptions(coordinator.NotificationOptions);
        NotificationPreferences = new(coordinator, notifications);
        AppearancePreferences = new(coordinator, SyncTerminalOptions);
        SyncTerminalOptions(coordinator);
        settingsCoordinator = coordinator;
        ShortcutPreferences = new(coordinator, shortcuts);
        Controls();
        return store;
    }

    async Task<Exception?> FlushSettingsOnCloseAsync()
    {
        if (loadingSettings == null) return null;
        var store = await loadingSettings;
        try
        {
            await store.FlushAsync();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }
    }

    async Task NotifySettingsSaveFailureAsync(Exception error)
    {
        AddSettingsWarning($"Could not save settings: {error.Message}");
        if (Content.XamlRoot == null) return;
        try
        {
            var dialog = new ContentDialog {
                Title = "Could not save settings",
                Content = error.Message,
                CloseButtonText = "Close anyway",
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = appTheme.RequestedTheme,
                XamlRoot = Content.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    void AddSettingsWarning(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (!settingsWarnings.Contains(message, StringComparer.Ordinal))
            settingsWarnings.Add(message);
        SettingsStatus.Text = string.Join(Environment.NewLine, settingsWarnings);
        SettingsStatus.Visibility = Visibility.Visible;
    }

    void ApplyNotice(NoticeTransition notice)
    {
        switch (notice)
        {
            case NoticeTransition.Show show:
                windowNotice = show;
                if (requested != null || card != null || !Connected) ShowWindowNotice();
                break;
            case NoticeTransition.Clear clear when windowNotice is { } current && clear.Matches(current.Message):
                ClearNotice(current);
                break;
        }
    }

    void ClearNotice(NoticeTransition.Show notice)
    {
        if (ReferenceEquals(windowNotice, notice)) windowNotice = null;
        if (ReferenceEquals(displayedNotice, notice)) ShowStatus();
    }

    void ShowWindowNotice() => ShowStatus(windowNotice?.Message ?? "",
        windowNotice?.Scope == NoticeScope.Pane ? StatusScope.Pane : StatusScope.Sidebar, windowNotice);

    void ShowStatus(string message = "", StatusScope scope = StatusScope.Sidebar, NoticeTransition.Show? source = null)
    {
        displayedNotice = source;
        Status.Text = message;
        Status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        statusScope = scope;
        UpdatePaneStatus();
    }

    void DismissPaneStatusClicked(object sender, RoutedEventArgs e) => operations.DismissPaneStatus();

    PaneStatusNotice? WindowUI.VisiblePaneStatus =>
        PaneStatusHost.Visibility == Visibility.Visible && PaneStatus.Text.Length != 0
            ? new(displayedNotice, windowNotice) : null;

    void WindowUI.ClearPaneStatus(bool clearNotice)
    {
        if (clearNotice) windowNotice = null;
        ShowStatus();
    }

    void UpdatePaneStatus(bool oneShot = false) => PaneStatusHost.Visibility =
        (oneShot || (card == null && statusScope != StatusScope.Sidebar)) && !sidebarOpen
            ? Visibility.Visible : Visibility.Collapsed;

    void ShowLayoutWarning(string? warning)
    {
        LayoutStatus.Text = warning ?? "";
        LayoutStatus.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void StopRefreshes()
    {
        if (refreshes == null) return;
        selection.Dispose();
        refreshes = null;
    }

    bool WindowUI.IsClosing => closing;
    bool WindowUI.SettingsReady => settingsCoordinator != null;
    void WindowUI.Apply(WindowTransition change) => Apply(change);

    // Finish dispatching Enter on the active space before a terminal can receive it.
    void WindowUI.AfterInput(Action action) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, action.Invoke);

    Func<bool, bool>? WindowUI.CaptureCardDismissal()
    {
        var coveredBy = cardView;
        return coveredBy == null ? null : restoreFocus =>
        {
            if (closing || cardView != coveredBy) return false;
            DismissCard(restoreFocus);
            return true;
        };
    }

    Action? CaptureFocusBeforeSegmentSelection()
    {
        if (WindowFocusMarker() is not Control control) return ((WindowUI)this).CaptureTerminalFocus();
        if (control is SidebarSegment) return null;
        var state = control.FocusState;
        return () =>
        {
            if (!closing && control.IsLoaded && control.IsEnabled) control.Focus(state);
        };
    }

    Action? WindowUI.CaptureTerminalFocus()
    {
        var focused = activationFocus ?? FocusedTerminalView();
        return focused == null ? null : () => RestorePaneFocus(focused);
    }

    // SelectionChanged already reflects the requested segment, not the list currently displayed.
    Core.SidebarMode WindowUI.CurrentSidebarMode => AgentRoster.Visibility == Visibility.Visible
        ? Core.SidebarMode.Agents : Core.SidebarMode.Spaces;

    void WindowUI.ShowSidebarMode(Core.SidebarMode mode)
    {
        bool agents = mode == Core.SidebarMode.Agents;
        SelectSegment(agents ? AgentsMode : SpacesMode);
        MachineBrowser.Visibility = agents ? Visibility.Collapsed : Visibility.Visible;
        AgentRoster.Visibility = agents ? Visibility.Visible : Visibility.Collapsed;
    }

    void SelectSegment(object segment)
    {
        if (ReferenceEquals(SidebarMode.SelectedItem, segment)) return;
        SidebarMode.SelectionChanged -= SidebarModeChanged;
        try { SidebarMode.SelectedItem = segment; }
        finally { SidebarMode.SelectionChanged += SidebarModeChanged; }
    }

    void SidebarModeChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = SidebarMode.SelectedItem;
        if (ReferenceEquals(selected, AgentsMode)) operations.SelectSidebarMode(Core.SidebarMode.Agents);
        else if (ReferenceEquals(selected, SpacesMode)) operations.SelectSidebarMode(Core.SidebarMode.Spaces);
        // Single-selection ListView permits Ctrl-click to deselect. A mode is always required.
        else if (selected == null && e.RemovedItems.Count != 0) SelectSegment(e.RemovedItems[0]);
    }

    readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    // The layout target, even while the toggle is reporting a new choice or the slot is still sliding.
    bool sidebarOpen;
    PaneConnection? typingBeforeToggle, activationFocus;
    Storyboard? sidebarAnimation;
    enum InstantCollapse { None, SubmitResize, Reveal }
    InstantCollapse instantCollapse;

    void LayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Sidebar.Width = Math.Min(280, e.NewSize.Width / 2);
        if (sidebarOpen && e.NewSize.Width < 800 && (e.PreviousSize.Width == 0 || e.PreviousSize.Width >= 800))
            ReflectSidebar(false);
        UpdateSidebar();
    }

    void SidebarToggled(object sender, RoutedEventArgs e)
    {
        if (SidebarToggle.IsChecked == sidebarOpen) return;
        // Only the activation that moved focus to this button may use its pre-activation marker.
        activationFocus = typingBeforeToggle;
        typingBeforeToggle = null;
        try { operations.SetSidebarOpen(SidebarToggle.IsChecked == true); }
        finally
        {
            activationFocus = null;
            // WinUI toggles before raising the event. Undo a rejected request, including the tab-strip bindings.
            if (SidebarToggle.IsChecked != sidebarOpen) SidebarToggle.IsChecked = sidebarOpen;
        }
    }

    bool WindowUI.IsSidebarOpen => sidebarOpen;

    void WindowUI.ShowSidebar(bool open)
    {
        ReflectSidebar(open);
        UpdateSidebar(toggled: true);
    }

    void ReflectSidebar(bool open)
    {
        sidebarOpen = open;
        SidebarToggle.IsChecked = open;
        UpdatePaneStatus();
    }

    void UpdateSidebar(bool toggled = false)
    {
        if (instantCollapse != InstantCollapse.None)
        {
            CompositionTarget.Rendering -= FinishInstantCollapse;
            instantCollapse = InstantCollapse.None;
        }
        bool open = sidebarOpen;
        double from = SidebarSlot.ActualWidth, to = open ? Sidebar.Width : 0;
        if (sidebarAnimation is { } previous)
        {
            previous.Completed -= SidebarAnimationCompleted;
            previous.Stop();
            sidebarAnimation = null;
        }
        terminalViewHost?.EndSidebarTransition();
        cardView?.EndSidebarTransition();
        bool slideEnabled = toggled && !options.NoSidebarAnimation && uiSettings.AnimationsEnabled;
        if (toggled && !open && from > 0 && !slideEnabled)
        {
            bool staged = terminalViewHost?.StageCollapse(from) == true;
            if (cardView != null) staged |= cardView.StageCollapse(from);
            if (staged)
            {
                instantCollapse = InstantCollapse.SubmitResize;
                CompositionTarget.Rendering += FinishInstantCollapse;
                return;
            }
        }
        SidebarSlot.Width = to;
        if (!slideEnabled || from == to)
        {
            Sidebar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        Sidebar.Visibility = Visibility.Visible;
        double fullWidth = Math.Max(0, WindowBody.ActualWidth - TerminalArea.Padding.Left - TerminalArea.Padding.Right);
        terminalViewHost?.Slide(open, fullWidth);
        cardView?.Slide(open, fullWidth, BackstageCard.BorderThickness);
        var slide = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromMilliseconds(open ? 220 : 140),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true };
        Storyboard.SetTarget(slide, SidebarSlot);
        Storyboard.SetTargetProperty(slide, "Width");
        var animation = sidebarAnimation = new Storyboard();
        animation.Children.Add(slide);
        animation.Completed += SidebarAnimationCompleted;
        animation.Begin();
    }

    void FinishInstantCollapse(object? sender, object e)
    {
        if (instantCollapse == InstantCollapse.SubmitResize) instantCollapse = InstantCollapse.Reveal;
        else if (instantCollapse == InstantCollapse.Reveal) UpdateSidebar();
    }

    void SidebarAnimationCompleted(object? sender, object e)
    {
        if (sender is Storyboard finished && finished == sidebarAnimation) UpdateSidebar();
    }

    void RefreshSnapshot()
    {
        if (!closing && refreshes != null) Apply(selection.Refresh());
    }

    void Apply(WindowTransition change)
    {
        // Carry XAML's own focus relocation across strip and add-button removal, not a user click between repaints.
        bool preserveCloseFocus = closeFocus != null && WindowFocusMarker() == closeFocus;
        var snapshot = change.Snapshot;
        if (shown.Connection == ConnectionState.Connecting && snapshot.Connection == ConnectionState.Connected)
        {
            windowNotice = null;
            ShowStatus();
        }
        if (shown != snapshot) backstage = null;
        shown = snapshot;
        if (snapshot.Connection == ConnectionState.Ended) StopRefreshes();
        bool captureCloseFocus;
        updatingSelection = true;
        try
        {
            ShowLayoutWarning(snapshot.DiagnosticWarning);
            ApplyTerminalView(change.TerminalView, out captureCloseFocus);
            ApplyNotice(change.Notice);
            EvictPaneViews(snapshot);
            var selected = SelectedSpaceIn(snapshot);
            ShowTerminalTabs(snapshot, selected);
            SpaceBackstage.Display("Space", selected == null ? 0 :
                Backstage.Count(new(selected.MachineId, selected.Id)));
            SyncNotifications();
            ShowMachineGroups(snapshot, selected?.Id);
            if (change.TerminalView is TerminalViewTransition.Select { ExpandMachine: { } owner }) ExpandMachine(owner);
            ShowAgents(snapshot);
            RefreshBackstage(snapshot);
        }
        finally { updatingSelection = false; }
        SelectionStatus(); Controls();
        if (captureCloseFocus) focusOnReady = (activeToken, WindowFocusMarker());
        if (preserveCloseFocus && closeFocus != null) closeFocus = WindowFocusMarker();
        if (!closing && change.Card is { } child && snapshot.FindBackstage(child) is { } entry)
            ShowCard(BackstageCardState.From(snapshot, entry));
    }

    void ShowMachineGroups(MultiplexerSnapshot snapshot, SpaceId? selected)
    {
        var machines = snapshot.Machines;
        var rows = MachineGroups.Children;
        var existing = rows.Cast<MachineSpaceGroup>().ToDictionary(g => g.Machine.Id);
        // Move a renamed group, not its unchanged neighbors. Insertions and removals alone
        // must not unmount a focused group, even if they change its absolute index.
        bool Moved(MachineId id, int index)
        {
            var before = rows.Cast<MachineSpaceGroup>().Take(index).Select(g => g.Machine.Id)
                .Where(key => snapshot.FindMachine(key) != null).ToHashSet();
            return !before.SetEquals(machines.TakeWhile(m => m.Id != id).Select(m => m.Id).Where(existing.ContainsKey));
        }
        for (int i = rows.Count - 1; i >= 0; --i)
        {
            var old = ((MachineSpaceGroup)rows[i]).Machine;
            var current = snapshot.FindMachine(old.Id);
            if (current == null || current.DisplayName != old.DisplayName && Moved(old.Id, i)) rows.RemoveAt(i);
        }
        for (int i = 0; i < machines.Length; ++i)
        {
            var machine = machines[i];
            if (!existing.TryGetValue(machine.Id, out var group))
            {
                group = new MachineSpaceGroup();
                group.ExpansionRequested += operations.SetMachineGroupExpanded;
                group.SpaceSelectionRequested += SpaceSelectionRequested;
                group.Stack.Click += (_, _) =>
                {
                    if (MachineGroup(group.Machine.Id) == group) operations.ShowMachineBackstage(group.Machine.Id);
                };
                group.CreateSpaceRequested += CreateSpaceRequested;
                group.ReconnectRequested += ReconnectRequested;
            }
            if (i == rows.Count || rows[i] != group)
            {
                if (rows.Contains(group)) rows.Remove(group);
                rows.Insert(i, group);
            }
            group.Stack.Display("Machine", Backstage.Count(new(machine.Id)));
            group.Display(machine, selected);
        }
    }

    MachineSpaceGroup? MachineGroup(MachineId id) =>
        MachineGroups.Children.Cast<MachineSpaceGroup>().FirstOrDefault(g => g.Machine.Id == id);

    bool? WindowUI.MachineGroupExpanded(MachineId id) => MachineGroup(id)?.IsExpanded;
    void WindowUI.ShowMachineGroup(MachineId id, bool expanded) => MachineGroup(id)?.ShowExpansion(expanded);
    void ExpandMachine(MachineId id) => MachineGroup(id)?.ShowExpansion(true);

    void ReconnectRequested(MachineSpaceGroup group)
    {
        if (MachineGroup(group.Machine.Id) == group) operations.ReconnectMachine(group.Machine.Id);
    }

    void SpaceSelectionRequested(MachineSpaceGroup group, SpaceId space, bool selected)
    {
        if (updatingSelection || MachineGroup(group.Machine.Id) != group) return;
        var target = new SpaceTarget(group.Machine.Id, space);
        if (selected) operations.SelectSpace(target);
        else operations.DeselectSpace(target);
    }

    void SyncTerminalOptions()
    {
        if (settingsCoordinator is { } coordinator) SyncTerminalOptions(coordinator);
    }

    void SyncTerminalOptions(SettingsCoordinator coordinator)
    {
        var next = TerminalOptions.Resolve(coordinator, appTheme.Sync(coordinator));
        // The first resolution can equal the initial snapshot and raise no Changed event.
        multiplexer!.SetLaunchDisplay(next.Scheme.ToDisplay());
        terminalOptions.Apply(next);
    }

    internal SettingsWindow.EditorContext CreateTerminalEditorContext(ulong settingsHwnd) =>
        new(settingsCoordinator!, terminalOptions, SyncTerminalOptions, settingsHwnd);

    void SettingsClicked(object sender, RoutedEventArgs e)
    {
        // Undo only this button's UIA focus move before activation. Windows handles the return.
        var captured = paneBeforeSettingsFocus;
        paneBeforeSettingsFocus = null;
        RestorePaneFocus(captured);
        operations.OpenSettings();
    }

    void WindowUI.ActivateSettings()
    {
        if (settingsWindow == null)
        {
            settingsWindow = new SettingsWindow(this, appTheme);
            settingsWindow.Activated += (_, e) =>
            {
                settingsActive = e.WindowActivationState != WindowActivationState.Deactivated;
                SyncNotifications();
            };
            settingsWindow.Closed += (_, _) =>
            {
                settingsWindow = null;
                settingsActive = false;
                SyncNotifications();
            };
        }
        settingsWindow.Activate();
    }

    void SelectionStatus()
    {
        if (requested != null || card != null || !Connected || closing) return;
        if (selection.OfflineGuidance is { } offline) ShowStatus(offline, StatusScope.Pane);
        else ShowWindowNotice();
    }
    void Controls()
    {
        if (TerminalTabs == null || SettingsButton == null) return;
        SettingsButton.IsEnabled = operations.CanOpenSettings;
        SidebarToggle.IsEnabled = operations.CanSetSidebarOpen;
        SidebarMode.IsEnabled = operations.CanSelectSidebarMode;
        MachineBrowser.IsEnabled = AgentRoster.IsEnabled = !closing && Connected;
        TerminalTabs.IsEnabled = MachineBrowser.IsEnabled && SelectedMachine?.State == MachineState.Connected;
        foreach (var group in MachineGroups.Children.Cast<MachineSpaceGroup>())
        {
            group.CanCreateSpace = operations.CanCreateSpace(group.Machine.Id);
            group.CanReconnect = operations.CanReconnectMachine(group.Machine.Id);
        }
        TerminalTabs.IsAddTabButtonVisible = operations.CanCreateTab;
    }
}
