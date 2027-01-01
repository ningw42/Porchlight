using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Porchlight.Terminal.WinUI;

internal sealed partial class TerminalDrawingArea : Grid
{
    internal void SetLinkCursor(bool hand) => ProtectedCursor = InputSystemCursor.Create(
        hand ? InputSystemCursorShape.Hand : InputSystemCursorShape.Arrow);
}

internal sealed partial class WinUIPointerPlatform(TerminalDrawingArea? area = null) : IPointerPlatform
{
    public void SetLinkCursor(bool hand) => area?.SetLinkCursor(hand);

    public uint WheelLines
    {
        get
        {
            const uint spiGetWheelScrollLines = 0x0068;
            // Both zero (disabled) and UINT_MAX (one page) are valid settings.
            return SystemParametersInfoW(spiGetWheelScrollLines, 0, out var lines, 0) != 0 ? lines : 3;
        }
    }

    public ClickMetrics GetClickMetrics(float scaleX, float scaleY)
    {
        const int smCxDoubleClk = 36, smCyDoubleClk = 37;
        static ushort Extent(int metric, float scale)
            => (ushort)GetSystemMetricsForDpi(metric, (uint)Math.Round(96 * scale));

        var time = (ulong)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);
        return new(time, GetDoubleClickTime() * 1_000_000UL, Extent(smCxDoubleClk, scaleX), Extent(smCyDoubleClk, scaleY));
    }

    public IDisposable StartTimer(uint intervalMs, Action tick)
    {
        var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        TypedEventHandler<DispatcherQueueTimer, object> onTick = (_, _) => tick();
        timer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        timer.IsRepeating = true;
        timer.Tick += onTick;
        timer.Start();
        return new PointerLease(() =>
        {
            timer.Stop();
            timer.Tick -= onTick;
        });
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetDoubleClickTime();

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SystemParametersInfoW(uint action, uint parameter, out uint value, uint flags);
}
