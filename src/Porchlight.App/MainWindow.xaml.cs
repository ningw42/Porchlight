using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;
using Windows.Graphics;
using Catalog = (Porchlight.Multiplexer.MultiplexerSnapshot Snapshot, Porchlight.Core.MachineDirectory Directory);

namespace Porchlight.App;

public sealed partial class MainWindow : Window
{
    readonly CancellationTokenSource lifetime = new();
    readonly CoreConnector connector = new();
    readonly InAppNotificationChannel inApp;
    NotificationCenter? notifications;
    readonly WorkspaceSelection selection = new(TimeProvider.System);
    readonly List<string> settingsWarnings = [];
    readonly AppTheme appTheme = new();
    LaunchOptions options = new();
    SettingsCoordinator? settingsCoordinator;
    CoreSession? session;
    internal NotificationPreferences NotificationPreferences { get; private set; } = null!;
    internal AppearancePreferences AppearancePreferences { get; private set; } = null!;
    SettingsWindow? settingsWindow;
    PaneConnection? paneBeforeSettingsFocus;
    HerdrCoreMultiplexer? multiplexer;
    CatalogRefreshQueue? refreshes;
    Catalog shown = (MultiplexerSnapshot.Empty, new([], []));
    MachineSnapshot? SelectedMachine => selection.Machine is { } machine
        ? shown.Snapshot.FindMachine(HerdrCoreMultiplexer.MachineIdOf(machine)) : null;
    SpaceSnapshot? SelectedSpace => selection.Machine is { } machine && selection.Space is { } space
        ? shown.Snapshot.FindSpace(HerdrCoreMultiplexer.SpaceIdOf(machine, space)) : null;
    TerminalSessionId? RequestedSession => requested == null ? null : HerdrCoreMultiplexer.SessionIdOf(requested);
    Task<SettingsStore>? loadingSettings;
    Task? connecting, retiringSession;
    bool closing, mayClose, updatingSelection, showingDisconnect;
    long selectionIntent;
    long? createIntent;
    string? viewerNotice;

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
            var stopNotifications = notifications?.DisposeAsync() ?? ValueTask.CompletedTask;
            settingsWindow?.Close(); Controls(); lifetime.Cancel();
            var stopCard = RetireCardView();
            ClearSelection();
            EvictRoots(new([], []));
            await Task.Yield(); // leave this synchronous cancellable event before calling Close
            var stop = session?.DisposeAsync().AsTask() ?? retiringSession;
            var flush = FlushSettingsOnCloseAsync();
            if (connecting != null) await connecting;
            await Task.WhenAll(retiringViews.Values.Append(stopCard));
            if (stop != null) await stop;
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
        connecting = ConnectAsync(options.Pipe);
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

    void ShowStatus(string message = "", bool disconnected = false)
    {
        Status.Text = message;
        Status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        showingDisconnect = disconnected;
        UpdateWorkspaceStatus();
    }

    void UpdateWorkspaceStatus() => WorkspaceStatusHost.Visibility =
        showingDisconnect && SidebarToggle.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;

    void ShowLayoutWarning(string? warning)
    {
        LayoutStatus.Text = warning ?? "";
        LayoutStatus.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
    }

    async Task ConnectAsync(string? explicitPipe)
    {
        bool pending = true;
        ShowStatus();
        try
        {
            var s = await connector.ConnectAsync(
                explicitPipe,
                onStarting: () => DispatcherQueue.TryEnqueue(() =>
                {
                    if (pending && !closing) ShowStatus("Starting herdr-core…");
                }),
                cancellationToken: lifetime.Token);
            pending = false;
            // Subscribing projects the first catalog synchronously, just like a reader update.
            var adapter = await Task.Run(() => new HerdrCoreMultiplexer(s));
            if (closing) { await s.DisposeAsync(); return; }
            session = s;
            multiplexer = adapter;
            ShowStatus();
            var dispatcher = DispatcherQueue;
            DispatcherQueueHandler? handler = null;
            refreshes = new CatalogRefreshQueue(
                drain => dispatcher.TryEnqueue(handler ??= drain.Invoke), () => RefreshList(s));
            multiplexer.SnapshotChanged += refreshes.Post;
            RefreshList(s, initial: true);
            _ = WatchGateway(s);
        }
        catch (OperationCanceledException) when (closing) { }
        catch (CoreException ex) { ShowStatus(ex.Message); }
        catch { ShowStatus("Cannot connect to the configured gateway."); }
        finally
        {
            pending = false;
            if (!closing) Controls();
        }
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

    void RefreshList(CoreSession s, bool initial = false)
    {
        if (session != s || closing) return;
        var next = multiplexer!.ReadCatalog();
        if (initial) selection.Start(next.Directory, options.Machine, options.Select, options.Browse);
        var previous = selection.LayoutTimeout;
        var entry = selection.Refresh(next.Directory, requested);
        if (selection.LayoutTimeout is { } timeout && timeout != previous) _ = FinishLateLayout(s, timeout);
        ShowScope(next, entry);
        if (entry?.Card is { } child) OpenCard(HerdrCoreMultiplexer.SessionIdOf(child.Target));
    }

    async Task FinishLateLayout(CoreSession s, Task timeout)
    {
        await timeout;
        if (selection.LayoutTimeout == timeout) RefreshList(s);
    }

    void ShowScope(Catalog next, WorkspaceEntry? entry = null)
    {
        // Removing the tab, then hiding the add button, can move focus twice in one repaint.
        // Carry only automatic changes across the repaint, not user focus changes between updates.
        bool preserveCloseFocus = CloseHasFocus;
        updatingSelection = true;
        try
        {
            var (snapshot, catalog) = next;
            var machine = selection.Machine;
            var handoff = entry == null ? ReconcileExit(catalog) : null;
            shown = next;
            if (handoff?.EnterSpace is { } neighbor) entry = selection.Enter(catalog, machine, neighbor);
            var space = selection.Space;
            ShowLayoutWarning(snapshot.DiagnosticWarning);
            if (entry != null)
            {
                viewerNotice = entry.Notice;
                if (space != null && entry.Root is { } target)
                    SelectTerminal(target, space.Id, handoff?.Focus ?? HandoffFocus.FromSelection);
                else ClearSelection();
            }
            else if (handoff != null) FollowExitedTab(catalog, handoff);
            EvictRoots(catalog);
            var selected = SelectedSpace;
            ShowTerminalTabs(selected?.Tabs ?? []);
            SpaceBackstage.Display("Space", selected == null ? 0 :
                snapshot.Backstage.Count(new BackstageScope(selected.MachineId, selected.Id).Contains));
            SyncWatch();
            ShowMachineGroups(snapshot, selected?.Id);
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
        if (updatingSelection || session == null || closing) return;
        var machine = HerdrCoreMultiplexer.FindMachine(shown.Directory, group.Machine.Id);
        var space = group.SelectedSpaceId is { } id ? HerdrCoreMultiplexer.FindSpace(shown.Directory, id) : null;
        ++selectionIntent;
        ShowScope(shown, selection.Enter(shown.Directory, machine, space));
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
        if (updatingSelection || closing || session == null || selection.Machine is not { } machine ||
            selection.Space is not { } space || SelectedSpace is not { } selectedSpace ||
            TerminalTabs.SelectedItem is not TabViewItem { Tag: TabId id } || shown.Snapshot.FindTab(id)?.SpaceId != selectedSpace.Id) return;
        ChooseTab(shown.Directory, machine, space, HerdrCoreMultiplexer.TargetOf(id));
    }

    void ChooseTab(MachineDirectory catalog, Machine machine, TerminalSpace space, TerminalRef target)
    {
        ++selectionIntent;
        selection.Enter(catalog, machine, space, target);
        if (requested == target)
        {
            if (selectedExit != null) selectedExit.CreatingShell = false;
        }
        else
        {
            viewerNotice = null;
            SelectTerminal(target, space.Id);
        }
        // Hide the outgoing selection before uncovering so navigation can't
        // acknowledge a covered turn on the tab we're leaving.
        DismissCard();
    }

    void SelectionStatus()
    {
        if (requested != null || card != null || session == null || closing) return;
        var offline = SelectedMachine?.OfflineGuidance;
        ShowStatus(offline ?? viewerNotice ?? "", disconnected: offline != null);
    }
    void Controls()
    {
        if (TerminalTabs == null || SettingsButton == null) return;
        SettingsButton.IsEnabled = settingsCoordinator != null && !closing;
        SidebarMode.IsEnabled = !closing;
        MachineBrowser.IsEnabled = AgentRoster.IsEnabled = !closing && session != null;
        TerminalTabs.IsEnabled = MachineBrowser.IsEnabled && SelectedMachine?.State == MachineState.Connected;
        var capabilities = shown.Snapshot.Capabilities;
        bool canCreate = !closing && !createIntent.HasValue;
        foreach (var group in MachineGroups.Children.Cast<MachineSpaceGroup>())
            group.CanCreateSpace = canCreate && capabilities.CanCreateSpace && group.Machine.State == MachineState.Connected;
        TerminalTabs.IsAddTabButtonVisible = canCreate && capabilities.CanCreateTab && SelectedSpace != null;
    }

    async Task WatchGateway(CoreSession s)
    {
        var end = await s.GatewayEnded;
        if (session != s || closing) return;
        // Clear the UI now, but keep the full teardown barrier for AppWindow.Closing.
        retiringSession = s.DisposeAsync().AsTask();
        ClearSelection();
        session = null;
        var empty = multiplexer!.ReadCatalog();
        multiplexer.SnapshotChanged -= refreshes!.Post;
        refreshes = null;
        multiplexer = null;
        selection.Enter(empty.Directory, null, null);
        notifications?.Clear();
        ShowScope(empty);
        ShowStatus(end.Message, disconnected: true);
    }
}
