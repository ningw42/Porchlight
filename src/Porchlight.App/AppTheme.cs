using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core.Configuration;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT;
using SystemComposition = Windows.UI.Composition;

namespace Porchlight.App;

// Owns WinUI 3 chrome theming (root RequestedTheme, AppWindowTitleBar.PreferredTheme,
// and Window.SystemBackdrop) for attached windows behind one ColorMode/WindowBackdrop source.
internal sealed class AppTheme
{
    sealed class WindowEntry(Window window, FrameworkElement root)
    {
        internal Window Window { get; } = window;
        internal FrameworkElement Root { get; } = root;
        internal WindowBackdrop? EffectiveBackdrop { get; private set; }
        internal SolidBackdrop? SolidBackdrop { get; private set; }

        internal void SyncBackdrop(WindowBackdrop requested, bool refreshMaterial)
        {
            var (target, create) = ResolveBackdrop(requested);
            if (EffectiveBackdrop == target && (!refreshMaterial || target == WindowBackdrop.None))
            {
                SolidBackdrop?.UpdateColor();
                return;
            }

            ClearSolidBackdrop();
            if (create != null)
            {
                try
                {
                    Window.SystemBackdrop = create();
                    EffectiveBackdrop = target;
                    return;
                }
                catch (COMException)
                {
                    // Fall back to the solid theme-aware surface if the OS rejects the material.
                }
            }

            Window.SystemBackdrop = null;
            SolidBackdrop = new SolidBackdrop(Window, Root);
            EffectiveBackdrop = WindowBackdrop.None;
        }

        internal void ClearSolidBackdrop()
        {
            SolidBackdrop?.Dispose();
            SolidBackdrop = null;
        }
    }

    readonly List<WindowEntry> attached = [];
    ColorMode mode = ColorMode.System;
    WindowBackdrop backdrop = WindowBackdrop.MicaAlt;
    bool applying;

    internal ElementTheme RequestedTheme => MapTheme(mode).Element;

    internal void Attach(Window window, Action? onThemeChanged = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.Content is not FrameworkElement root)
            throw new InvalidOperationException("Window content must be a FrameworkElement before attaching AppTheme.");
        if (attached.Any(entry => ReferenceEquals(entry.Window, window)))
            return;

        var entry = new WindowEntry(window, root);
        Apply(entry);
        attached.Add(entry);

        TypedEventHandler<FrameworkElement, object> themeChanged = (_, _) =>
        {
            entry.SolidBackdrop?.UpdateColor();
            if (!applying) onThemeChanged?.Invoke();
        };
        root.ActualThemeChanged += themeChanged;

        void OnClosed(object sender, WindowEventArgs args)
        {
            window.Closed -= OnClosed;
            root.ActualThemeChanged -= themeChanged;
            attached.Remove(entry);
            entry.ClearSolidBackdrop();
            window.SystemBackdrop = null;
        }
        window.Closed += OnClosed;
    }

    internal TerminalScheme Sync(SettingsCoordinator coordinator)
    {
        bool modeChanged = coordinator.Mode != mode;
        bool backdropChanged = coordinator.Backdrop != backdrop;
        if (modeChanged || backdropChanged)
        {
            mode = coordinator.Mode;
            backdrop = coordinator.Backdrop;
            foreach (var entry in attached)
                Apply(entry);
        }
        return coordinator.ResolveScheme(attached[0].Root.ActualTheme == ElementTheme.Light);
    }

    void Apply(WindowEntry entry)
    {
        var (elementTheme, titleBarTheme) = MapTheme(mode);
        bool returningToSystem = elementTheme == ElementTheme.Default && entry.Root.RequestedTheme != elementTheme;
        bool wasApplying = applying;
        applying = true;
        try
        {
            if (entry.Root.RequestedTheme != elementTheme)
                entry.Root.RequestedTheme = elementTheme;
            if (AppWindowTitleBar.IsCustomizationSupported() && entry.Window.AppWindow.TitleBar.PreferredTheme != titleBarTheme)
                entry.Window.AppWindow.TitleBar.PreferredTheme = titleBarTheme;
            // WinUI 1.8 can leave the native caption material in the old forced theme
            // even after the XAML root and title bar return to System.
            entry.SyncBackdrop(backdrop, refreshMaterial: returningToSystem);
        }
        finally
        {
            applying = wasApplying;
        }
    }

    static (WindowBackdrop Effective, Func<SystemBackdrop>? Create) ResolveBackdrop(WindowBackdrop requested) => requested switch
    {
        WindowBackdrop.Mica when MicaController.IsSupported() => (WindowBackdrop.Mica, static () => new MicaBackdrop { Kind = MicaKind.Base }),
        WindowBackdrop.MicaAlt when MicaController.IsSupported() => (WindowBackdrop.MicaAlt, static () => new MicaBackdrop { Kind = MicaKind.BaseAlt }),
        WindowBackdrop.Acrylic when DesktopAcrylicController.IsSupported() => (WindowBackdrop.Acrylic, static () => new DesktopAcrylicBackdrop()),
        _ => (WindowBackdrop.None, null)
    };

    static (ElementTheme Element, TitleBarTheme TitleBar) MapTheme(ColorMode mode) => mode switch
    {
        ColorMode.Light => (ElementTheme.Light, TitleBarTheme.Light),
        ColorMode.Dark => (ElementTheme.Dark, TitleBarTheme.Dark),
        _ => (ElementTheme.Default, TitleBarTheme.UseDefaultAppMode)
    };

    // Theme- and High-Contrast-aware solid backdrop bound directly to the window's
    // ICompositionSupportsSystemBackdrop layer (same composition slot as MicaBackdrop
    // and DesktopAcrylicBackdrop, avoiding managed SystemBackdrop subclass instability
    // across runtime backdrop swaps in Windows App SDK 1.8).
    sealed class SolidBackdrop : IDisposable
    {
        // WinUI 3 SolidBackgroundFillColorBase values (#F3F3F3 Light, #202020 Dark).
        static readonly Color LightBackgroundColor = Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3);
        static readonly Color DarkBackgroundColor = Color.FromArgb(0xFF, 0x20, 0x20, 0x20);

        readonly FrameworkElement root;
        readonly DispatcherQueue dispatcherQueue;
        readonly AccessibilitySettings accessibilitySettings = new();
        readonly UISettings uiSettings = new();
        ICompositionSupportsSystemBackdrop? target;
        SystemComposition.Compositor? compositor;
        SystemComposition.CompositionColorBrush? brush;
        volatile bool disposed;

        internal SolidBackdrop(Window window, FrameworkElement root)
        {
            this.root = root;
            dispatcherQueue = window.DispatcherQueue;
            dispatcherQueue.EnsureSystemDispatcherQueue();
            target = window.As<ICompositionSupportsSystemBackdrop>();
            compositor = new SystemComposition.Compositor();
            brush = compositor.CreateColorBrush(ResolveColor());
            target.SystemBackdrop = brush;
            root.Loaded += OnRootLoaded;
            uiSettings.ColorValuesChanged += OnColorValuesChanged;
        }

        internal void UpdateColor()
        {
            if (disposed || brush == null) return;
            brush.Color = ResolveColor();
        }

        void OnRootLoaded(object sender, RoutedEventArgs e) => UpdateColor();

        void OnColorValuesChanged(UISettings sender, object args)
        {
            if (disposed) return;
            dispatcherQueue.TryEnqueue(UpdateColor);
        }

        Color ResolveColor()
        {
            if (accessibilitySettings.HighContrast)
                return uiSettings.UIElementColor(UIElementType.Window);
            var theme = root.ActualTheme != ElementTheme.Default ? root.ActualTheme : root.RequestedTheme;
            bool isLight = theme switch
            {
                ElementTheme.Light => true,
                ElementTheme.Dark => false,
                _ => IsLiveSystemThemeLight(uiSettings)
            };
            return isLight ? LightBackgroundColor : DarkBackgroundColor;
        }

        // Query live OS app theme when both ActualTheme and RequestedTheme are Default before Activate()
        // (Application.Current.RequestedTheme stays frozen at startup after a live OS theme switch).
        static bool IsLiveSystemThemeLight(UISettings settings)
        {
            var background = settings.GetColorValue(UIColorType.Background);
            return (5 * background.G + 2 * background.R + background.B) > 8 * 128;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            root.Loaded -= OnRootLoaded;
            uiSettings.ColorValuesChanged -= OnColorValuesChanged;
            if (target != null)
            {
                target.SystemBackdrop = null;
                target = null;
            }
            brush?.Dispose();
            brush = null;
            compositor?.Dispose();
            compositor = null;
        }
    }
}
