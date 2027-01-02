using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Porchlight.Terminal.WinUI;

public sealed partial class TerminalView
{
    private AppWindow? textWindow;
    // LayoutUpdated reports DIP arrangement, not rasterization. RootChanged
    // can change the scale without another layout pass at the same DIP size.
    private (Size Root, Rect Panel)? arranged;

    private TsfWindow? BindTextServices()
    {
        if (textWindow is not { } window || XamlRoot is not { } root) return null;
        var owner = (HWND)Win32Interop.GetWindowFromWindowId(window.Id);
        var input = PInvoke.GetFocus();
        bool Focused() => !disposed && activationRoot == root && textWindow == window &&
            ReferenceEquals(FocusManager.GetFocusedElement(root), this) && PInvoke.GetActiveWindow() == owner &&
            PInvoke.GetFocus() == input && PInvoke.IsChild(owner, input) &&
            PInvoke.GetWindowThreadProcessId(input) == PInvoke.GetCurrentThreadId();
        return Focused() ? new(input, Focused, () => TextLayout(root, owner)) : null;
    }

    private TsfLayout? TextLayout(XamlRoot root, HWND owner)
    {
        if (awaitingLayout || PanelViewport() is not { } viewport) return null;
        var scale = root.RasterizationScale;
        var transform = Panel.TransformToVisual(null);
        if (PInvoke.IsIconic(owner)) return new(viewport, scale, default, transform.TransformBounds);
        // During restore the HWND can already have its new size while XAML
        // and the last frame still describe the maximized panel.
        if (!PInvoke.GetClientRect(owner, out var client) ||
            Math.Abs(root.Size.Width * scale - client.Width) > 0.5 ||
            Math.Abs(root.Size.Height * scale - client.Height) > 0.5 ||
            arranged != Placement(root, transform)) return null;
        System.Drawing.Point origin = default;
        if (!PInvoke.ClientToScreen(owner, ref origin)) return null;
        return new(viewport, scale, new(origin.X, origin.Y, client.Width, client.Height), transform.TransformBounds);
    }

    private (Size, Rect) Placement(XamlRoot root, GeneralTransform transform) =>
        (root.Size, transform.TransformBounds(new(0, 0, Panel.ActualWidth, Panel.ActualHeight)));

    private void ObserveTextPlacement(XamlRoot? root)
    {
        if (textWindow is not null) textWindow.Changed -= WindowChanged;
        Panel.LayoutUpdated -= TextArranged;
        arranged = null;
        textWindow = root?.ContentIslandEnvironment is { } environment
            ? AppWindow.GetFromWindowId(environment.AppWindowId) : null;
        if (textWindow is null) return;
        textWindow.Changed += WindowChanged;
        Panel.LayoutUpdated += TextArranged;
        TextArranged(null, EventArgs.Empty);
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender == textWindow) controller.NotifyCompositionLayout();
    }

    private void TextArranged(object? sender, object args)
    {
        if (!Panel.IsLoaded || XamlRoot is not { } root) return;
        var next = Placement(root, Panel.TransformToVisual(null));
        if (arranged == next) return;
        arranged = next;
        controller.NotifyCompositionLayout();
    }
}
