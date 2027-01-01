namespace Porchlight.Terminal.WinUI;

internal readonly record struct PointerPosition(double XPx, double YPx)
{
    internal static PointerPosition FromDips(double x, double y, float scaleX, float scaleY)
        => new(x * scaleX, y * scaleY);
}

internal readonly record struct ClickMetrics(ulong TimeNs, ulong IntervalNs, ushort WidthPx, ushort HeightPx);

internal sealed class PointerLease(Action release) : IDisposable
{
    private Action? cleanup = release;
    public void Dispose() => Interlocked.Exchange(ref cleanup, null)?.Invoke();
}

internal interface IPointerPlatform
{
    void SetLinkCursor(bool hand);
    uint WheelLines { get; }
    ClickMetrics GetClickMetrics(float scaleX, float scaleY);
    IDisposable StartTimer(uint intervalMs, Action tick);
}
