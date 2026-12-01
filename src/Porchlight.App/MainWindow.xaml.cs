using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Porchlight.Core;
using Porchlight.Core.Configuration;
using Windows.Graphics;

namespace Porchlight.App;

public sealed partial class MainWindow : Window
{
    sealed record Target(string MachineId, string Address);
    readonly CancellationTokenSource lifetime = new();
    readonly SpaceTabMemory spaceTabs = new();
    readonly List<string> settingsWarnings = [];
    LaunchOptions options = new();
    SettingsStore? settingsStore;
    SettingsCoordinator? settingsCoordinator;
    CoreSession? session;
    internal AppearancePreferences AppearancePreferences { get; private set; } = null!;
    SettingsWindow? settingsWindow;
    HerdMachine? selectedMachine;
    TerminalSpace? selectedSpace;
    Task? loadingSettings, connecting;
    bool busy, closing, mayClose, active, updatingSelection, startupPending, creating, settingsReady;
    long selectionIntent;
    string? viewerNotice;

    public MainWindow()
    {
        InitializeComponent();
        viewerHost = new(PaneHost);
        appearance.Changed += ApplyLiveAppearance;
        PaneHost.ActualThemeChanged += (_, _) => SyncAppearance();
        ConfigureTitleBar();
        AppWindow.Resize(new SizeInt32(1440, 960));
        Activated += (_, e) => { active = e.WindowActivationState != WindowActivationState.Deactivated; SendFocus(); };
        AppWindow.Closing += async (_, e) =>
        {
            if (mayClose) return;
            e.Cancel = true;
            if (closing) return;
            closing = true; settingsWindow?.Close(); Controls(); lifetime.Cancel();
            RequestViewer(null);
            await Task.Yield(); // leave this synchronous cancellable event before calling Close
            var stop = session?.DisposeAsync().AsTask();
            var flush = FlushSettingsOnCloseAsync();
            if (connecting != null) await connecting;
            await changingViewer;
            if (stop != null) await stop;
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
        try
        {
            options = LaunchOptions.Parse(args);
            storageRoot = SettingsHost.Resolve(options);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowStatus($"Launch settings: {ex.Message} Correct the options and reopen Porchlight.");
            return;
        }

        if (options.ImportedScheme == null && options.ImportedFont != null)
            Title = "Porchlight · Windows Terminal font";

        loadingSettings = LoadSettingsAsync(storageRoot);

        try
        {
            var endpoint = options.Pipe == null ? CoreEndpoint.Discover() : CoreEndpoint.Select(options.Pipe);
            connecting = ConnectTo(endpoint);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowStatus($"Launch settings: {ex.Message} Correct the options and reopen Porchlight.");
        }
    }

    async Task LoadSettingsAsync(StorageRoot? storageRoot)
    {
        var warnings = new Progress<string>(AddSettingsWarning);
        var store = await SettingsStore.OpenAsync(storageRoot, warnings);
        settingsStore = store;
        if (closing) return;
        var coordinator = new SettingsCoordinator(store, options.AppearanceOverrides);
        settingsCoordinator = coordinator;
        AppearancePreferences = new(coordinator, SyncAppearance);
        SyncAppearance();
        settingsReady = true;
        Controls();
    }

    async Task<Exception?> FlushSettingsOnCloseAsync()
    {
        if (loadingSettings != null) await loadingSettings;
        if (settingsStore == null) return null;
        try
        {
            await settingsStore.FlushAsync();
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
    void ShowStatus(string message = "")
    {
        Status.Text = message;
        Status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void ShowLayoutWarning(string? warning)
    {
        LayoutStatus.Text = warning ?? "";
        LayoutStatus.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
    }

    static string SetupMessage(Exception ex) => ex switch {
        CoreException { IsConnectionTimeout: true } => "",
        CoreException or FormatException or ArgumentException or IOException => ex.Message,
        _ => "Cannot connect to the configured gateway."
    };

    async Task ConnectTo(CoreEndpoint endpoint)
    {
        busy = true; Controls();
        ShowStatus();
        try
        {
            var s = await CoreSession.ConnectAsync(endpoint, lifetime.Token);
            if (closing) { await s.DisposeAsync(); return; }
            session = s;
            s.CatalogChanged += () => DispatcherQueue.TryEnqueue(() => RefreshList(s));
            RefreshList(s, initial: true);
            _ = WatchGateway(s);
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception ex) { ShowStatus(SetupMessage(ex)); }
        finally { busy = false; Controls(); }
    }

    readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    Storyboard? sidebarAnimation;
    SwapChainPanel? expandingSurface;

    void LayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Sidebar.Width = Math.Min(280, e.NewSize.Width / 2);
        if (e.NewSize.Width < 800 && (e.PreviousSize.Width == 0 || e.PreviousSize.Width >= 800))
            SidebarToggle.IsChecked = false;
        UpdateSidebar(animate: false);
    }

    void SidebarToggled(object sender, RoutedEventArgs e)
    {
        if (SidebarSlot?.IsLoaded == true) UpdateSidebar(animate: !options.NoSidebarAnimation);
    }

    void UpdateSidebar(bool animate)
    {
        bool open = SidebarToggle.IsChecked == true;
        double from = SidebarSlot.ActualWidth, to = open ? Sidebar.Width : 0;
        if (sidebarAnimation is { } previous)
        {
            previous.Completed -= SidebarAnimationCompleted;
            previous.Stop();
            sidebarAnimation = null;
        }
        if (expandingSurface is { } held)
        {
            held.ClearValue(FrameworkElement.MinWidthProperty);
            expandingSurface = null;
        }
        SidebarSlot.Width = to;
        if (!animate || from == to || !uiSettings.AnimationsEnabled)
        {
            Sidebar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            PaneHost.Width = double.NaN;
            PaneHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            return;
        }

        Sidebar.Visibility = Visibility.Visible;
        // On expansion move column one with the divider, but don't shrink the swap chain until
        // its origin has arrived. Otherwise DWM can show the narrow buffer at the old origin.
        // Hold only the drawing surface so the padding and scrollbar still fit.
        // Cleanup uses ClearValue, so don't replace an existing local MinWidth or binding.
        if (open && mountedAppearance != null && viewerHost.Surface() is SwapChainPanel { ActualWidth: > 0 } surface &&
            surface.ReadLocalValue(FrameworkElement.MinWidthProperty) == DependencyProperty.UnsetValue)
        {
            expandingSurface = surface;
            surface.MinWidth = surface.ActualWidth;
            PaneHost.Width = double.NaN;
            PaneHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            // Collapse reveals the wide grid from the left. If there is no known drawing
            // surface to hold on expansion, clip the whole host from the right instead.
            PaneHost.Width = Math.Max(0, Workspace.ActualWidth - WorkspaceFrame.Padding.Left - WorkspaceFrame.Padding.Right);
            PaneHost.HorizontalAlignment = open ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }
        var slide = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromMilliseconds(open ? 220 : 140),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true };
        Storyboard.SetTarget(slide, SidebarSlot);
        Storyboard.SetTargetProperty(slide, "Width");
        var animation = sidebarAnimation = new Storyboard();
        animation.Children.Add(slide);
        animation.Completed += SidebarAnimationCompleted;
        animation.Begin();
    }

    void SidebarAnimationCompleted(object? sender, object e)
    {
        if (sender is Storyboard finished && finished == sidebarAnimation) UpdateSidebar(animate: false);
    }

    void RefreshList(CoreSession s, bool initial = false, bool useAvailableLayout = false)
    {
        if (session != s || closing) return;
        var catalog = s.Directory;
        var machine = catalog.Machines.FirstOrDefault(m => m.Id == selectedMachine?.Id);
        if (initial)
        {
            var address = options.Select;
            var alias = options.Machine ?? (address?.Contains('/') == true ? address.Split('/')[0] : null);
            machine = catalog.Machines.FirstOrDefault(m => alias == null ? m.IsLocal : m.Name == alias);
            startupPending = true;
        }
        if (startupPending)
        {
            // Space order and membership can change with the first layout reply. Wait only for
            // this machine, not for checkout names or other machines, before committing a viewer.
            if (machine != null && catalog.AwaitingLayout(machine) && !useAvailableLayout)
            {
                if (initial) _ = FinishStartupIfLayoutIsLate(s);
                ShowScope(catalog, machine, null);
                return;
            }
            startupPending = false;
            var start = machine == null ? null : catalog.StartupSpace(machine, options.Select);
            viewerNotice = machine == null ? "The requested machine is not available." :
                machine.Available && options.Select != null && start == null ? "The requested terminal is not live on this machine." : null;
            if (!options.Browse && start != null && options.Select is { } exact)
                spaceTabs.Remember(machine!, start, exact);
            ShowScope(catalog, machine, start, enterSpace: !options.Browse);
            return;
        }
        var spaces = machine == null ? [] : catalog.SpacesFor(machine);
        var space = spaces.FirstOrDefault(x => selectedSpace != null && x.Id == selectedSpace.Id);
        if (requested is { } locate && machine != null && locate.MachineId == machine.Id)
        {
            // Never let a reused alias, or a late metadata reply, select a different viewer.
            var t = catalog.Terminals.FirstOrDefault(t => t.Address == locate.Address && t.MachineAlias == (machine.IsLocal ? null : machine.Name));
            if (t != null) space = t.Space;
        }
        ShowScope(catalog, machine, space);
    }

    async Task FinishStartupIfLayoutIsLate(CoreSession s)
    {
        // doc.get is optional. An unresponsive peer must not hide a live tab indefinitely.
        try { await Task.Delay(TimeSpan.FromSeconds(3), lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (session == s && startupPending) RefreshList(s, useAvailableLayout: true);
    }

    void ShowScope(MachineDirectory catalog, HerdMachine? machine, TerminalSpace? space, bool enterSpace = false)
    {
        updatingSelection = true;
        try
        {
            selectedMachine = machine; selectedSpace = space;
            ShowLayoutWarning(catalog.LayoutWarning);
            ShowMachineGroups(catalog);
            var items = machine != null && space != null ? catalog.TerminalsIn(machine, space) : [];
            if (enterSpace)
            {
                // Startup, a sidebar switch or a new shell hands off the viewer; a catalog repaint
                // does only to finish a confirmed close.
                SelectTerminal(machine != null && space != null && spaceTabs.Enter(machine, space, items) is { } address
                    ? new(machine.Id, address) : null);
            }
            else FollowClosedTab(catalog, items);
            ShowTerminalTabs(machine, items);
        }
        finally { updatingSelection = false; }
        SelectionStatus(); Controls();
    }

    void ShowMachineGroups(MachineDirectory catalog)
    {
        // Reuse each Expander by core ID so directory updates don't reset expansion or focus.
        var machines = catalog.Machines;
        var rows = MachineGroups.Children;
        var existing = rows.Cast<MachineSpaceGroup>().ToDictionary(g => g.Machine.Id);
        for (int i = 0; i < machines.Count; ++i)
        {
            var m = machines[i];
            if (!existing.TryGetValue(m.Id, out var group))
            {
                group = new MachineSpaceGroup();
                group.SpaceChanged += SpaceChanged;
                group.CreateSpaceRequested += CreateSpaceRequested;
                rows.Insert(i, group);
            }
            else if (rows[i] != group)
            {
                rows.Remove(group);
                rows.Insert(i, group);
            }
            group.Display(m, catalog.SpacesFor(m), m.Id == selectedMachine?.Id ? selectedSpace : null);
        }
        while (rows.Count > machines.Count) rows.RemoveAt(rows.Count - 1);
    }

    void SpaceChanged(MachineSpaceGroup group)
    {
        if (updatingSelection || session == null || busy || closing) return;
        var catalog = session.Directory;
        var machine = catalog.Machines.FirstOrDefault(m => m.Id == group.Machine.Id);
        var space = machine != null && group.SelectedSpace is { } pick ? catalog.SpacesFor(machine).FirstOrDefault(s => s.Id == pick.Id) : null;
        ++selectionIntent; startupPending = false; viewerNotice = null;
        ShowScope(catalog, machine, space, enterSpace: true);
    }

    void SyncAppearance()
    {
        if (settingsCoordinator is not { } coordinator) return;
        var families = coordinator.FontFamilies;
        appearance.Apply(new TerminalAppearance(
            coordinator.EffectiveFont,
            coordinator.ResolveScheme(PaneHost.ActualTheme == ElementTheme.Light),
            coordinator.CursorShape,
            coordinator.CursorBlink) {
            FamilyOverride = families is { Length: > 0 } ? FontFamilyList.Format(families.Value) : null
        });
    }

    internal SettingsWindow.EditorContext CreateTerminalEditorContext(ulong settingsHwnd) =>
        new(settingsCoordinator!, appearance, SyncAppearance, settingsHwnd);

    void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (closing || !settingsReady || settingsCoordinator == null) return;
        if (settingsWindow == null)
        {
            settingsWindow = new SettingsWindow(this);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
        }
        settingsWindow.Activate();
    }

    void TerminalSelected(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSelection || closing || busy || session == null || selectedMachine is not { Available: true } machine ||
            selectedSpace is not { } space || TerminalTabs.SelectedItem is not TabViewItem { Tag: Target target } || target.MachineId != machine.Id) return;
        ++selectionIntent; startupPending = false; viewerNotice = null;
        spaceTabs.Remember(machine, space, target.Address);
        SelectTerminal(target);
    }

    void SelectionStatus()
    {
        if (requested != null || session == null || closing) return;
        ShowStatus(startupPending ? "" : viewerNotice ?? (selectedMachine is { Available: false } m
            ? $"{m.DisplayName}: {m.State.Replace('_', ' ')}. Check the connection in HerdR, then reopen Porchlight." : ""));
    }
    void Controls()
    {
        if (TerminalTabs == null || SettingsButton == null) return;
        bool idle = !busy && !closing;
        SettingsButton.IsEnabled = settingsReady && !closing;
        MachineBrowser.IsEnabled = idle && session != null;
        TerminalTabs.IsEnabled = MachineBrowser.IsEnabled && selectedMachine is { Available: true };
        bool canCreate = idle && !creating && session?.SupportsCreate == true;
        foreach (var group in MachineGroups.Children.Cast<MachineSpaceGroup>())
            group.CanCreateSpace = canCreate && group.Machine.Available;
        TerminalTabs.IsAddTabButtonVisible = canCreate && selectedMachine is { Available: true } && selectedSpace != null;
    }

    async Task WatchGateway(CoreSession s)
    {
        var end = await s.Completion;
        if (session != s || closing) return;
        session = null; startupPending = false;
        SelectTerminal(null);
        ShowScope(new([], []), null, null);
        ShowStatus(end.Message);
    }
}
