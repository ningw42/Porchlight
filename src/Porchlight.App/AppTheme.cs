using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Porchlight.Core.Configuration;
using Windows.Foundation;

namespace Porchlight.App;

// Owns WinUI 3 chrome theming (root RequestedTheme, MicaBackdrop via root ActualTheme,
// and AppWindowTitleBar.PreferredTheme) for attached windows behind one ColorMode source.
internal sealed class AppTheme
{
    sealed class TrackedWindow(
        Window window,
        FrameworkElement root,
        TypedEventHandler<object, WindowEventArgs> closedHandler,
        TypedEventHandler<FrameworkElement, object>? themeChangedHandler)
    {
        public Window Window { get; } = window;
        public FrameworkElement Root { get; } = root;
        public TypedEventHandler<object, WindowEventArgs> ClosedHandler { get; } = closedHandler;
        public TypedEventHandler<FrameworkElement, object>? ThemeChangedHandler { get; } = themeChangedHandler;
    }

    readonly List<TrackedWindow> attached = [];
    ColorMode mode = ColorMode.System;
    bool applying;

    internal ElementTheme RequestedTheme => ToElementTheme(mode);

    internal void Attach(Window window, Action? onThemeChanged = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.Content is not FrameworkElement root)
            throw new InvalidOperationException("Window content must be a FrameworkElement before attaching AppTheme.");
        if (attached.Any(t => ReferenceEquals(t.Window, window)))
            return;

        Apply(window, root);

        TypedEventHandler<FrameworkElement, object>? themeChangedHandler = null;
        if (onThemeChanged != null)
        {
            themeChangedHandler = (_, _) =>
            {
                if (!applying) onThemeChanged();
            };
            root.ActualThemeChanged += themeChangedHandler;
        }

        TrackedWindow? entry = null;
        TypedEventHandler<object, WindowEventArgs> closedHandler = (_, _) =>
        {
            if (entry != null) Detach(entry);
        };
        entry = new(window, root, closedHandler, themeChangedHandler);
        attached.Add(entry);
        window.Closed += closedHandler;
    }

    internal TerminalScheme Sync(SettingsCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        if (coordinator.Mode != mode)
        {
            mode = coordinator.Mode;
            bool wasApplying = applying;
            applying = true;
            try
            {
                foreach (var entry in attached)
                    Apply(entry.Window, entry.Root);
            }
            finally
            {
                applying = wasApplying;
            }
        }
        bool isLight = attached.Count > 0 && attached[0].Root.ActualTheme == ElementTheme.Light;
        return coordinator.ResolveScheme(isLight);
    }

    void Apply(Window window, FrameworkElement root)
    {
        bool wasApplying = applying;
        applying = true;
        try
        {
            var theme = RequestedTheme;
            if (root.RequestedTheme != theme)
                root.RequestedTheme = theme;
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var titleBarTheme = ToTitleBarTheme(mode);
                if (window.AppWindow.TitleBar.PreferredTheme != titleBarTheme)
                    window.AppWindow.TitleBar.PreferredTheme = titleBarTheme;
            }
        }
        finally
        {
            applying = wasApplying;
        }
    }

    void Detach(TrackedWindow entry)
    {
        attached.Remove(entry);
        entry.Window.Closed -= entry.ClosedHandler;
        if (entry.ThemeChangedHandler != null)
            entry.Root.ActualThemeChanged -= entry.ThemeChangedHandler;
    }

    static ElementTheme ToElementTheme(ColorMode mode) => mode switch
    {
        ColorMode.Light => ElementTheme.Light,
        ColorMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    static TitleBarTheme ToTitleBarTheme(ColorMode mode) => mode switch
    {
        ColorMode.Light => TitleBarTheme.Light,
        ColorMode.Dark => TitleBarTheme.Dark,
        _ => TitleBarTheme.UseDefaultAppMode
    };
}
