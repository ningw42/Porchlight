using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Porchlight.Core.Configuration;
using Windows.Foundation;

namespace Porchlight.App;

// Owns WinUI 3 chrome theming (root RequestedTheme, MicaBackdrop via root ActualTheme,
// and AppWindowTitleBar.PreferredTheme) for attached windows behind one ColorMode source.
internal sealed class AppTheme
{
    readonly List<(Window Window, FrameworkElement Root)> attached = [];
    ColorMode mode = ColorMode.System;
    bool applying;

    internal ElementTheme RequestedTheme => MapTheme(mode).Element;

    internal void Attach(Window window, Action? onThemeChanged = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.Content is not FrameworkElement root)
            throw new InvalidOperationException("Window content must be a FrameworkElement before attaching AppTheme.");
        if (attached.Any(entry => ReferenceEquals(entry.Window, window)))
            return;

        Apply(window, root);

        var entry = (window, root);
        attached.Add(entry);

        TypedEventHandler<FrameworkElement, object>? themeChanged = null;
        if (onThemeChanged != null)
        {
            themeChanged = (_, _) =>
            {
                if (!applying) onThemeChanged();
            };
            root.ActualThemeChanged += themeChanged;
        }

        TypedEventHandler<object, WindowEventArgs> onClosed = null!;
        onClosed = (_, _) =>
        {
            window.Closed -= onClosed;
            if (themeChanged != null)
                root.ActualThemeChanged -= themeChanged;
            attached.Remove(entry);
        };
        window.Closed += onClosed;
    }

    internal TerminalScheme Sync(SettingsCoordinator coordinator)
    {
        if (coordinator.Mode != mode)
        {
            mode = coordinator.Mode;
            foreach (var (window, root) in attached)
                Apply(window, root);
        }
        return coordinator.ResolveScheme(attached[0].Root.ActualTheme == ElementTheme.Light);
    }

    void Apply(Window window, FrameworkElement root)
    {
        var (elementTheme, titleBarTheme) = MapTheme(mode);
        bool wasApplying = applying;
        applying = true;
        try
        {
            if (root.RequestedTheme != elementTheme)
                root.RequestedTheme = elementTheme;
            if (AppWindowTitleBar.IsCustomizationSupported() && window.AppWindow.TitleBar.PreferredTheme != titleBarTheme)
                window.AppWindow.TitleBar.PreferredTheme = titleBarTheme;
        }
        finally
        {
            applying = wasApplying;
        }
    }

    static (ElementTheme Element, TitleBarTheme TitleBar) MapTheme(ColorMode mode) => mode switch
    {
        ColorMode.Light => (ElementTheme.Light, TitleBarTheme.Light),
        ColorMode.Dark => (ElementTheme.Dark, TitleBarTheme.Dark),
        _ => (ElementTheme.Default, TitleBarTheme.UseDefaultAppMode)
    };
}
