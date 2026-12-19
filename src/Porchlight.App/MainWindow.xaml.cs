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
using Catalog = (Porchlight.Multiplexer.MultiplexerSnapshot Snapshot, Porchlight.Core.MachineDirectory Directory, Porchlight.Core.CoreSession? Session);

namespace Porchlight.App;

public sealed partial class MainWindow : Window
{
    readonly CancellationTokenSource lifetime = new();
    readonly InAppNotificationChannel inApp;
    NotificationCenter? notifications;
    WorkspaceSelection selection = null!;
    readonly List<string> settingsWarnings = [];
    readonly AppTheme appTheme = new();
    LaunchOptions options = new();
    SettingsCoordinator? settingsCoordinator;
    CoreSession? session => shown.Session;
    internal NotificationPreferences NotificationPreferences { get; private set; } = null!;
    internal AppearancePreferences AppearancePreferences { get; private set; } = null!;
    SettingsWindow? settingsWindow;
    PaneConnection? paneBeforeSettingsFocus;
    IMultiplexer? multiplexer;
    Func<Catalog> readCatalog = null!; // Temporary M6–M7 bridge on the same adapter.
    CatalogRefreshQueue? refreshes;
    Catalog shown = (MultiplexerSnapshot.Connecting(0), new([], []), null);
    bool Connected => shown.Snapshot.Connection == ConnectionState.Connected;
    MachineSnapshot? SelectedMachine => selection?.Machine is { } machine ? shown.Snapshot.FindMachine(machine) : null;
    SpaceSnapshot? SelectedSpace => selection?.Space is { } space ? shown.Snapshot.FindSpace(space) : null;
    Task<SettingsStore>? loadingSettings;
    bool closing, mayClose, updatingSelection;
    enum StatusScope { Sidebar, Workspace, Backstage }
    StatusScope statusScope;
    (string? Text, StatusScope Scope) viewerNotice;

    public MainWindow()
    {
        // Set the physical outer bounds before the first XAML layout can collapse the sidebar.
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int width = (int)Math.Round(area.Width * 0.8), height = (int)Math.Round(area.Height * 0.8);
        AppWindow.MoveAndResize(new RectInt32(
            area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));

        InitializeComponent();
        inApp = new(NoticeHost, PaneHost);
        WorkspaceFrame.SizeChanged += (_, e) =>
            NoticeHost.Width = Math.Clamp(e.NewSize.Width - NoticeHost.Margin.Left - NoticeHost.Margin.Right, 0, 344);
        SidebarToggle.GettingFocus += (_, e) => typingBeforeToggle = cardView != null && e.FocusState != FocusState.Keyboard ? FocusedViewer() : null;
        SidebarToggle.LostFocus += (_, _) => typingBeforeToggle = null;
        SidebarToggle.PreviewKeyDown += (_, _) => typingBeforeToggle = null;
        // UI Automation can focus a segment before selecting it even with pointer focus disabled.
        PaneConnection? typingPane = null;
        SidebarMode.GettingFocus += (_, e) => typingPane = e.FocusState == FocusState.Keyboard ? null : FocusedViewer();
        SidebarMode.SelectionChanged += (_, e) =>
        {
            // Single-selection ListView permits Ctrl-click to deselect. A mode is always required.
            if (SidebarMode.SelectedItem == null && e.RemovedItems.Count != 0) SidebarMode.SelectedItem = e.RemovedItems[0];
            RestorePaneFocus(typingPane);
        };
        SidebarMode.LostFocus += (_, _) => typingPane = null;
        SettingsButton.AutomationFocusRequested += () => paneBeforeSettingsFocus = FocusedViewer();
        SettingsButton.LosingFocus += (_, _) => paneBeforeSettingsFocus = null;
        // A physical press on the already-focused button is a new interaction, not that Invoke.
        SettingsButton.RegisterPropertyChangedCallback(Button.IsPressedProperty, (_, _) => paneBeforeSettingsFocus = null);
        terminalOptions.Changed += ApplyLiveTerminalOptions;
        ConfigureTitleBar();
        appTheme.Attach(this, SyncTerminalOptions);
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.PointerActivated) inApp.PreserveActivationClick();
            mainActive = e.WindowActivationState != WindowActivationState.Deactivated;
            viewerHost?.Activate(mainActive);
            cardView?.Activate(mainActive);
            ActivationChanged(mainActive);
        };
        AppWindow.Changed += (_, _) => { if (settingsActive) SyncNotifications(); };
        AppWindow.Closing += async (_, e) =>
        {
            if (mayClose) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            StopRefreshes();
            var stop = multiplexer?.DisposeAsync() ?? ValueTask.CompletedTask;
            var stopNotifications = notifications?.DisposeAsync() ?? ValueTask.CompletedTask;
            settingsWindow?.Close(); Controls(); lifetime.Cancel();
            var stopCard = RetireCardView();
            ClearSelection();
            foreach (var id in roots.Keys.ToArray()) EvictRoot(id);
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
        StorageRoot? storageRoot;
        ISystemNotificationChannel? system;
        try
        {
            options = LaunchOptions.Parse(args);
            storageRoot = SettingsHost.Resolve(options);
            system = options.NoNotifications ? null : options.NotificationLog is { } path
                ? new RecordedNotificationChannel(path) : new WindowsNotificationChannel(DispatcherQueue);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowStatus($"Launch settings: {ex.Message} Correct the options and reopen Porchlight.");
            return;
        }

        if (options.Appearance.ImportedScheme == null && options.Appearance.ImportedFont != null)
            Title = "Porchlight · Windows Terminal font";

        loadingSettings = LoadSettingsAsync(storageRoot, system);
        var adapter = DesktopApp.OpenMultiplexer(options);
        multiplexer = adapter;
        readCatalog = adapter.ReadCatalog;
        var dispatcher = DispatcherQueue;
        DispatcherQueueHandler? handler = null;
        refreshes = new(drain => dispatcher.TryEnqueue(handler ??= drain.Invoke), RefreshSnapshot);
        selection = new(TimeProvider.System, refreshes.Post, options.Browse);
        multiplexer.SnapshotChanged += refreshes.Post;
        RefreshSnapshot();
        StartHyperlinkFixture();
    }

    partial void StartHyperlinkFixture();

    async Task<SettingsStore> LoadSettingsAsync(StorageRoot? storageRoot, ISystemNotificationChannel? system)
    {
        var warnings = new Progress<string>(AddSettingsWarning);
        var store = await SettingsStore.OpenAsync(storageRoot, warnings);
        if (closing)
        {
            if (system != null) await system.DisposeAsync();
            return store;
        }
        var coordinator = new SettingsCoordinator(store, options.Appearance);
        settingsCoordinator = coordinator;
        // Leave early edges in the ledger until the first drain can apply the saved rules.
        notifications = new(inApp, system, coordinator.NotificationOptions);
        notifications.Activated += ActivateNotification;
        NotificationPreferences = new(coordinator, notifications);
        AppearancePreferences = new(coordinator, SyncTerminalOptions);
        SyncNotifications();
        SyncTerminalOptions();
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

    void ShowViewerNotice(string message)
    {
        viewerNotice = (message, StatusScope.Sidebar);
        ShowStatus(message);
    }

    void ApplyNotice(NoticeTransition notice)
    {
        switch (notice)
        {
            case NoticeTransition.Show show:
                viewerNotice = (show.Message, StatusScope.Sidebar);
                if (requested != null) ShowStatus(show.Message);
                break;
            case NoticeTransition.Clear clear when clear.OnlyIf == null || clear.OnlyIf == viewerNotice.Text:
                if (viewerNotice.Text == Status.Text) ShowStatus();
                viewerNotice = default;
                break;
        }
    }

    void ShowStatus(string message = "", StatusScope scope = StatusScope.Sidebar)
    {
        Status.Text = message;
        Status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        statusScope = scope;
        UpdateWorkspaceStatus();
    }

    void DismissWorkspaceStatusClicked(object sender, RoutedEventArgs e)
    {
        if (viewerNotice.Text == Status.Text) viewerNotice = default;
        ShowStatus();
    }

    void UpdateWorkspaceStatus(bool oneShot = false) => WorkspaceStatusHost.Visibility =
        card == null && (oneShot || statusScope != StatusScope.Sidebar) && SidebarToggle.IsChecked != true
            ? Visibility.Visible : Visibility.Collapsed;

    void ShowLayoutWarning(string? warning)
    {
        LayoutStatus.Text = warning ?? "";
        LayoutStatus.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void StopRefreshes()
    {
        if (refreshes == null) return;
        multiplexer!.SnapshotChanged -= refreshes.Post;
        selection.Dispose();
        refreshes = null;
    }

    readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    PaneConnection? typingBeforeToggle;
    Storyboard? sidebarAnimation;
    enum InstantCollapse { None, SubmitResize, Reveal }
    InstantCollapse instantCollapse;

    void LayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Sidebar.Width = Math.Min(280, e.NewSize.Width / 2);
        if (e.NewSize.Width < 800 && (e.PreviousSize.Width == 0 || e.PreviousSize.Width >= 800))
            SidebarToggle.IsChecked = false;
        UpdateSidebar();
    }

    void SidebarToggled(object sender, RoutedEventArgs e)
    {
        if (SidebarSlot?.IsLoaded != true) return;
        UpdateWorkspaceStatus();
        UpdateSidebar(toggled: true);
        RestorePaneFocus(typingBeforeToggle);
        typingBeforeToggle = null;
    }

    void UpdateSidebar(bool toggled = false)
    {
        if (instantCollapse != InstantCollapse.None)
        {
            CompositionTarget.Rendering -= FinishInstantCollapse;
            instantCollapse = InstantCollapse.None;
        }
        bool open = SidebarToggle.IsChecked == true;
        double from = SidebarSlot.ActualWidth, to = open ? Sidebar.Width : 0;
        if (sidebarAnimation is { } previous)
        {
            previous.Completed -= SidebarAnimationCompleted;
            previous.Stop();
            sidebarAnimation = null;
        }
        viewerHost?.EndSidebarTransition();
        cardView?.EndSidebarTransition();
        bool slideEnabled = toggled && !options.NoSidebarAnimation && uiSettings.AnimationsEnabled;
        if (toggled && !open && from > 0 && !slideEnabled)
        {
            bool staged = viewerHost?.StageCollapse(from) == true;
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
        double fullWidth = Math.Max(0, Workspace.ActualWidth - WorkspaceFrame.Padding.Left - WorkspaceFrame.Padding.Right);
        viewerHost?.Slide(open, fullWidth);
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
        if (closing || refreshes == null) return;
        var next = readCatalog();
        var snapshot = next.Snapshot;
        if (snapshot.Connection == ConnectionState.Connecting)
        {
            shown = next;
            ShowStatus(snapshot.Status ?? "");
            Controls();
            return;
        }
        if (snapshot.Connection == ConnectionState.Ended)
        {
            bool wasConnected = Connected;
            var cleared = selection.Refresh(snapshot);
            StopRefreshes();
            notifications?.Clear();
            ShowScope(next, cleared);
            ShowStatus(snapshot.Status!, wasConnected ? StatusScope.Workspace : StatusScope.Sidebar);
            return;
        }
        if (shown.Snapshot.Connection == ConnectionState.Connecting) ShowStatus();
        var change = selection.Refresh(snapshot, requested);
        ShowScope(next, change);
        if (change.Card is { } child) OpenCard(child);
    }

    void ShowScope(Catalog next, WorkspaceTransition change)
    {
        // Removing the tab, then hiding the add button, can move focus twice in one repaint.
        // Carry only automatic changes across the repaint, not user focus changes between updates.
        bool preserveCloseFocus = CloseHasFocus;
        updatingSelection = true;
        try
        {
            var (snapshot, catalog, _) = next;
            // Reconcile against the outgoing strip while a just-settled launch still suppresses handoff.
            var handoff = change.Viewer is ViewerTransition.Keep ? ReconcileExit(catalog) : null;
            shown = next;
            if (handoff != null) change = FollowExitedTab(snapshot, handoff) ?? change;
            ShowLayoutWarning(snapshot.DiagnosticWarning);
            if (change.Viewer is ViewerTransition.Select select)
            {
                SelectTerminal(select.Pane, handoff?.Focus ?? HandoffFocus.FromSelection, select.Renew);
                if (change.Notice is NoticeTransition.Keep && viewerNotice.Text is { } kept)
                    ShowStatus(kept, viewerNotice.Scope);
            }
            else if (change.Viewer is ViewerTransition.Clear) ClearSelection();
            SyncCreationState();
            ApplyNotice(change.Notice);
            EvictRoots(snapshot);
            var selected = SelectedSpace;
            ShowTerminalTabs(selected?.Tabs ?? []);
            SpaceBackstage.Display("Space", selected == null ? 0 :
                snapshot.Backstage.Count(new BackstageScope(selected.MachineId, selected.Id).Contains));
            SyncWatch();
            ShowMachineGroups(snapshot, selected?.Id);
            if (change.Viewer is ViewerTransition.Select { ExpandMachine: { } owner }) ExpandMachine(owner);
            ShowAgents(snapshot);
            RefreshBackstage(snapshot);
        }
        finally { updatingSelection = false; }
        SelectionStatus(); Controls();
        if (preserveCloseFocus && closeFocus != null) closeFocus = WorkspaceFocus();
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
                group.SpaceChanged += SpaceChanged;
                group.SpaceInvoked += () =>
                {
                    if (selection.AwaitingCreatedSelection) SpaceChanged(group);
                    if (cardView is not { } coveredBy) return;
                    // Finish dispatching Enter before restoring focus to a terminal that could consume it.
                    DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (!closing && cardView == coveredBy) DismissCard();
                    });
                };
                group.Stack.Click += (_, _) => ShowPicker(group.Stack, new(group.Machine.Id));
                group.CreateSpaceRequested += CreateSpaceRequested;
            }
            if (i == rows.Count || rows[i] != group)
            {
                if (rows.Contains(group)) rows.Remove(group);
                rows.Insert(i, group);
            }
            group.Stack.Display("Machine", snapshot.Backstage.Count(new BackstageScope(machine.Id).Contains));
            group.Display(machine, selected);
        }
    }

    void ExpandMachine(MachineId id) =>
        MachineGroups.Children.Cast<MachineSpaceGroup>().FirstOrDefault(g => g.Machine.Id == id)?.Expand();

    void SpaceChanged(MachineSpaceGroup group)
    {
        if (updatingSelection || !Connected || closing) return;
        ShowScope(shown, selection.EnterSpace(shown.Snapshot, group.Machine.Id, group.SelectedSpaceId));
        DismissCard();
    }

    void SyncTerminalOptions()
    {
        if (settingsCoordinator is not { } coordinator) return;
        terminalOptions.Apply(TerminalOptions.Resolve(coordinator, appTheme.Sync(coordinator)));
    }

    internal SettingsWindow.EditorContext CreateTerminalEditorContext(ulong settingsHwnd) =>
        new(settingsCoordinator!, terminalOptions, SyncTerminalOptions, settingsHwnd);

    void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (closing || settingsCoordinator == null) return;
        // Leave focus in the current pane before switching windows. Windows can then restore
        // it on normal activation, even if another application is in front when Settings closes.
        RestorePaneFocus(paneBeforeSettingsFocus);
        paneBeforeSettingsFocus = null;
        if (settingsWindow == null)
        {
            settingsWindow = new SettingsWindow(this, appTheme);
            settingsWindow.Activated += (_, e) =>
            {
                settingsActive = e.WindowActivationState != WindowActivationState.Deactivated;
                ActivationChanged(settingsActive);
            };
            settingsWindow.Closed += (_, _) =>
            {
                settingsWindow = null;
                settingsActive = false;
                ActivationChanged(false);
            };
        }
        settingsWindow.Activate();
    }

    void TerminalSelected(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSelection || closing || !Connected || SelectedSpace is not { } space ||
            TerminalTabs.SelectedItem is not TabViewItem { Tag: TabId id } || shown.Snapshot.FindTab(id)?.SpaceId != space.Id) return;
        ChooseTab(id);
    }

    void ChooseTab(TabId id)
    {
        if (selection.ChooseTab(shown.Snapshot, id).Viewer is ViewerTransition.Select select) ChoosePane(select.Pane);
    }

    void ChoosePane(TerminalSessionId pane)
    {
        if (requested == pane)
            ApplyNotice(new NoticeTransition.Clear(WorkspaceSelection.CreationSlowNotice));
        else
        {
            viewerNotice = default;
            SelectTerminal(pane);
        }
        SyncCreationState();
        // Hide the outgoing selection before uncovering so navigation can't
        // acknowledge a covered turn on the tab we're leaving.
        DismissCard();
    }

    void SelectionStatus()
    {
        if (requested != null || card != null || !Connected || closing) return;
        if (SelectedMachine?.OfflineGuidance is { } offline) ShowStatus(offline, StatusScope.Workspace);
        else ShowStatus(viewerNotice.Text ?? "", viewerNotice.Scope);
    }
    void Controls()
    {
        if (TerminalTabs == null || SettingsButton == null) return;
        SettingsButton.IsEnabled = settingsCoordinator != null && !closing;
        SidebarMode.IsEnabled = !closing;
        MachineBrowser.IsEnabled = AgentRoster.IsEnabled = !closing && Connected;
        TerminalTabs.IsEnabled = MachineBrowser.IsEnabled && SelectedMachine?.State == MachineState.Connected;
        foreach (var group in MachineGroups.Children.Cast<MachineSpaceGroup>())
            group.CanCreateSpace = !closing && selection.CanCreateSpace(shown.Snapshot, group.Machine.Id);
        TerminalTabs.IsAddTabButtonVisible = !closing && SelectedSpace is { } space && selection.CanCreateTab(shown.Snapshot, space.Id);
    }
}
