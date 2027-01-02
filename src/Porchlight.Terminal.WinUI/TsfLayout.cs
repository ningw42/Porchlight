using System.Drawing;
using Windows.Foundation;

namespace Porchlight.Terminal.WinUI;

// Native extents are already in surface pixels. Transform in DIPs, then
// round only the final root coordinates and add the signed client origin.
internal readonly record struct TsfLayout(Viewport Viewport, double RootScale, Rectangle Client, Func<Rect, Rect> ToRoot)
{
    internal Rectangle Screen => Client.IsEmpty ? Rectangle.Empty :
        Rectangle.Intersect(Client, Map(new(0, 0, (int)Viewport.WidthPx, (int)Viewport.HeightPx)));

    internal (Rectangle Bounds, bool Clipped) VisibleExtent(NativeMethods.TextExtent extent)
    {
        if (extent.RightPx <= extent.LeftPx || Client.IsEmpty) return (Rectangle.Empty, true);
        var bounds = Map(Rectangle.FromLTRB(extent.LeftPx, extent.TopPx, extent.RightPx, extent.BottomPx));
        var visible = Rectangle.Intersect(bounds, Screen);
        if (visible.Width <= 0 || visible.Height <= 0) return (Rectangle.Empty, true);
        return (visible, extent.Clipped != 0 || bounds != visible);
    }

    private Rectangle Map(Rectangle pixels)
    {
        var bounds = ToRoot(new(pixels.Left / Viewport.ScaleX, pixels.Top / Viewport.ScaleY,
            pixels.Width / Viewport.ScaleX, pixels.Height / Viewport.ScaleY));
        int x = Client.Left + (int)Math.Round(bounds.Left * RootScale);
        int y = Client.Top + (int)Math.Round(bounds.Top * RootScale);
        return Rectangle.FromLTRB(x, y, Math.Max(x + 1, Client.Left + (int)Math.Round(bounds.Right * RootScale)),
            Math.Max(y + 1, Client.Top + (int)Math.Round(bounds.Bottom * RootScale)));
    }
}
