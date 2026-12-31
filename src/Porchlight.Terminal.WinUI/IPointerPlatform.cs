namespace Porchlight.Terminal.WinUI;

internal readonly record struct PointerPosition(double XPx, double YPx)
{
    internal static PointerPosition FromDips(double x, double y, float scaleX, float scaleY)
        => new(x * scaleX, y * scaleY);
}

internal readonly record struct ClickMetrics(ulong TimeNs, ulong IntervalNs, ushort WidthPx, ushort HeightPx);

internal interface IPointerPlatform
{
    uint WheelLines { get; }
    ClickMetrics GetClickMetrics(float scaleX, float scaleY);
    IDisposable StartTimer(uint intervalMs, Action tick);
}
