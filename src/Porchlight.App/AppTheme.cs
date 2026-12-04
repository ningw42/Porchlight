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
using WinUIComposition = Windows.UI.Composition;

namespace Porchlight.App;

// Owns WinUI 3 chrome theming (root RequestedTheme, AppWindowTitleBar.PreferredTheme,
// and Window.SystemBackdrop) for attached windows behind one ColorMode/WindowBackdrop source.
internal sealed class AppTheme
{
    enum EffectiveBackdrop
    {
        Mica,
        MicaAlt,
        Acrylic,
        Solid
    }

    sealed class WindowEntry(Window window, FrameworkElement root)
    {
        internal Window Window { get; } = window;
        internal FrameworkElement Root { get; } = root;
        internal EffectiveBackdrop? EffectiveBackdrop { get; set; }
        internal SolidBackdrop? SolidBackdrop { get; set; }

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
        if (coordinator.Mode != mode || coordinator.Backdrop != backdrop)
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
        var targetBackdrop = ResolveEffectiveBackdrop(backdrop);
        bool wasApplying = applying;
        applying = true;
        try
        {
            if (entry.Root.RequestedTheme != elementTheme)
                entry.Root.RequestedTheme = elementTheme;
            if (AppWindowTitleBar.IsCustomizationSupported() && entry.Window.AppWindow.TitleBar.PreferredTheme != titleBarTheme)
                entry.Window.AppWindow.TitleBar.PreferredTheme = titleBarTheme;
            if (entry.EffectiveBackdrop != targetBackdrop)
                ApplyBackdrop(entry, targetBackdrop);
            else
                entry.SolidBackdrop?.UpdateColor();
        }
        finally
        {
            applying = wasApplying;
        }
    }

    static void ApplyBackdrop(WindowEntry entry, EffectiveBackdrop target)
    {
        entry.ClearSolidBackdrop();
        if (target != EffectiveBackdrop.Solid)
        {
            try
            {
                entry.Window.SystemBackdrop = CreateSystemBackdrop(target);
                entry.EffectiveBackdrop = target;
                return;
            }
            catch (COMException)
            {
                // Fall back to the solid theme-aware surface if the OS rejects the material.
            }
        }

        entry.Window.SystemBackdrop = null;
        entry.SolidBackdrop = new SolidBackdrop(entry.Window, entry.Root);
        entry.EffectiveBackdrop = EffectiveBackdrop.Solid;
    }

    static EffectiveBackdrop ResolveEffectiveBackdrop(WindowBackdrop requested) => requested switch
    {
        WindowBackdrop.Mica => MicaController.IsSupported() ? EffectiveBackdrop.Mica : EffectiveBackdrop.Solid,
        WindowBackdrop.MicaAlt => MicaController.IsSupported() ? EffectiveBackdrop.MicaAlt : EffectiveBackdrop.Solid,
        WindowBackdrop.Acrylic => DesktopAcrylicController.IsSupported() ? EffectiveBackdrop.Acrylic : EffectiveBackdrop.Solid,
        _ => EffectiveBackdrop.Solid
    };

    static SystemBackdrop CreateSystemBackdrop(EffectiveBackdrop kind) => kind switch
    {
        EffectiveBackdrop.Mica => new MicaBackdrop { Kind = MicaKind.Base },
        EffectiveBackdrop.MicaAlt => new MicaBackdrop { Kind = MicaKind.BaseAlt },
        EffectiveBackdrop.Acrylic => new DesktopAcrylicBackdrop(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported system backdrop kind.")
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
        [ThreadStatic]
        static object? systemDispatcherQueueController;

        readonly FrameworkElement root;
        readonly DispatcherQueue dispatcherQueue;
        readonly AccessibilitySettings accessibilitySettings = new();
        readonly UISettings uiSettings = new();
        ICompositionSupportsSystemBackdrop? target;
        WinUIComposition.Compositor? compositor;
        WinUIComposition.CompositionColorBrush? brush;
        volatile bool disposed;

        internal SolidBackdrop(Window window, FrameworkElement root)
        {
            this.root = root;
            dispatcherQueue = window.DispatcherQueue;
            EnsureSystemDispatcherQueue();
            target = window.As<ICompositionSupportsSystemBackdrop>();
            compositor = new WinUIComposition.Compositor();
            brush = compositor.CreateColorBrush(ResolveColor());
            target.SystemBackdrop = brush;
            uiSettings.ColorValuesChanged += OnColorValuesChanged;
        }

        internal void UpdateColor()
        {
            if (disposed || brush == null) return;
            brush.Color = ResolveColor();
        }

        void OnColorValuesChanged(UISettings sender, object args)
        {
            if (disposed) return;
            dispatcherQueue.TryEnqueue(UpdateColor);
        }

        Color ResolveColor()
        {
            if (accessibilitySettings.HighContrast)
                return uiSettings.GetColorValue(UIColorType.Background);
            bool isLight = root.ActualTheme switch
            {
                ElementTheme.Light => true,
                ElementTheme.Dark => false,
                _ => Application.Current.RequestedTheme == ApplicationTheme.Light
            };
            return isLight ? LightBackgroundColor : DarkBackgroundColor;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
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

        static void EnsureSystemDispatcherQueue()
        {
            if (Windows.System.DispatcherQueue.GetForCurrentThread() != null || systemDispatcherQueueController != null)
                return;

            var options = new DispatcherQueueOptions
            {
                dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                threadType = 2,    // DQTYPE_THREAD_CURRENT
                apartmentType = 2  // DQTAT_COM_STA
            };
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out systemDispatcherQueueController));
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DispatcherQueueOptions
        {
            internal int dwSize;
            internal int threadType;
            internal int apartmentType;
        }

        [DllImport("CoreMessaging.dll", ExactSpelling = true)]
        static extern int CreateDispatcherQueueController(
            DispatcherQueueOptions options,
            [MarshalAs(UnmanagedType.IUnknown)] out object? dispatcherQueueController);
    }
}
