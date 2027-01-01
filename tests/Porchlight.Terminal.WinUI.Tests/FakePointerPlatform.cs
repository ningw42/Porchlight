namespace Porchlight.Terminal.WinUI.Tests;

internal sealed class FakePointerPlatform : IPointerPlatform
{
    public List<bool> Hand { get; } = [];
    public void SetLinkCursor(bool hand) => Hand.Add(hand);
    public ulong TimeNs { get; set; } = 1;
    public ClickMetrics GetClickMetrics(float scaleX, float scaleY) => new(TimeNs, 500_000_000, 4, 4);
    public uint WheelLines { get; set; } = 3;
    public uint IntervalMs { get; private set; }
    public Action? Tick { get; private set; }

    public IDisposable StartTimer(uint intervalMs, Action tick)
    {
        if (Tick is not null) throw new InvalidOperationException("Timer already running.");
        IntervalMs = intervalMs;
        Tick = tick;
        return new PointerLease(() => Tick = null);
    }
}
