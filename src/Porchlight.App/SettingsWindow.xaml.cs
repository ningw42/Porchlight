using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Porchlight.Core.Configuration;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace Porchlight.App;

public sealed partial class SettingsWindow : Window
{
    internal sealed record EditorContext(SettingsCoordinator Coordinator, TerminalOptionsState TerminalOptions, Action SyncTerminalOptions, ulong Hwnd);
    readonly MainWindow owner;
    readonly SUBCLASSPROC layoutMessages;

    internal SettingsWindow(MainWindow owner, AppTheme appTheme)
    {
        this.owner = owner;
        InitializeComponent();
        // WinUI retains Window handlers after close (microsoft/microsoft-ui-xaml#11734).
        // Avoid x:Bind's Activated subscription and revoke our own Closed handler below.
        SettingsTitleBar.Title = Title;
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            SettingsTitleBar.Visibility = Visibility.Visible;
            SetTitleBar(SettingsTitleBar);
            TitleBarFrame.Attach(this);
        }
        appTheme.Attach(this);
        layoutMessages = OnLayoutMessage;
        PInvoke.SetWindowSubclass((HWND)WinRT.Interop.WindowNative.GetWindowHandle(this), layoutMessages, 0, 0);
        // Give the window a focus target before the page chooses its first editor.
        CategoryPage.Loaded += (_, _) => AppearanceCategory.Focus(FocusState.Programmatic);
        Categories.SelectedItem = AppearanceCategory;
        // NavigationView wraps Tab to its first item, even when a different page is open.
        CategoryPage.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Tab && Categories.SelectedItem is Control category &&
                !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down) &&
                ReferenceEquals(e.OriginalSource, FocusManager.FindLastFocusableElement(CategoryPage)))
                e.Handled = category.Focus(FocusState.Keyboard);
        };
        Categories.PreviewKeyDown += (_, e) =>
        {
            if (CategoryPage.Content is ShortcutsSettingsPage shortcuts) shortcuts.HandleFindShortcut(e);
        };
        Closed += OnClosed;

        // Size in DIPs on the main window's monitor; AppWindow coordinates are physical pixels.
        var parent = owner.AppWindow;
        var display = DisplayArea.GetFromWindowId(parent.Id, DisplayAreaFallback.Nearest);
        var area = display.WorkArea;
        var scale = owner.Content.XamlRoot.RasterizationScale;
        int width = Math.Min((int)(920 * scale), area.Width), height = Math.Min((int)(560 * scale), area.Height);
        int x = Math.Clamp(parent.Position.X + (parent.Size.Width - width) / 2, area.X, area.X + area.Width - width);
        int y = Math.Clamp(parent.Position.Y + (parent.Size.Height - height) / 2, area.Y, area.Y + area.Height - height);

        // A cross-DPI move can scale the entire rectangle again. Move the hidden window at
        // minimum size so it stays on the target display, then set both position and size.
        if (DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).DisplayId != display.DisplayId)
            AppWindow.MoveAndResize(new RectInt32(area.X, area.Y, 1, 1));
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    LRESULT OnLayoutMessage(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam, nuint id, nuint data)
    {
        // WM_INPUTLANGCHANGE goes to the active top-level HWND. Also refresh on return
        // if the user switched layouts in a different window on the same UI thread.
        if (message == PInvoke.WM_INPUTLANGCHANGE || (message == PInvoke.WM_ACTIVATE && (ushort)wParam.Value != 0))
            DispatcherQueue.TryEnqueue(() => (CategoryPage.Content as ShortcutsSettingsPage)?.RefreshKeyboardLayout());
        return PInvoke.DefSubclassProc(hwnd, message, wParam, lParam);
    }

    void OnClosed(object sender, WindowEventArgs args)
    {
        Closed -= OnClosed;
        PInvoke.RemoveWindowSubclass((HWND)WinRT.Interop.WindowNative.GetWindowHandle(this), layoutMessages, 0);
        // Stop the renderer while the Settings HWND and its XAML island are still valid.
        (CategoryPage.Content as TerminalSettingsPage)?.ClosePreview();
        (CategoryPage.Content as ShortcutsSettingsPage)?.Dismiss();
    }

    void CategorySelected(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer == AppearanceCategory)
            CategoryPage.Navigate(typeof(AppearanceSettingsPage), owner.AppearancePreferences);
        else if (args.SelectedItemContainer == NotificationsCategory)
            CategoryPage.Navigate(typeof(NotificationsSettingsPage), owner.NotificationPreferences);
        else if (args.SelectedItemContainer == ShortcutsCategory)
            CategoryPage.Navigate(typeof(ShortcutsSettingsPage), owner.ShortcutPreferences);
        else if (args.SelectedItemContainer == TerminalCategory)
        {
            var hwnd = (ulong)WinRT.Interop.WindowNative.GetWindowHandle(this);
            CategoryPage.Navigate(typeof(TerminalSettingsPage), owner.CreateTerminalEditorContext(hwnd));
        }
    }
}
