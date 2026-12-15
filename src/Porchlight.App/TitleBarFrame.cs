using Microsoft.UI.Xaml;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;
using static Windows.Win32.PInvoke;
using static Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX;

namespace Porchlight.App;

// Corrects WinUI's maximized WM_NCCALCSIZE top inset when ExtendsContentIntoTitleBar is active,
// using the target monitor's DPI rather than the primary display's system metrics.
internal static class TitleBarFrame
{
    const nuint SubclassId = 1;
    static readonly SUBCLASSPROC Callback = OnWindowMessage;

    internal static void Attach(Window window)
    {
        var hwnd = (HWND)WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (!hwnd.IsNull)
            SetWindowSubclass(hwnd, Callback, SubclassId, 0);
    }

    static unsafe LRESULT OnWindowMessage(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam, nuint subclassId, nuint refData)
    {
        if (message == WM_NCDESTROY)
        {
            RemoveWindowSubclass(hwnd, Callback, subclassId);
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        if (message != WM_NCCALCSIZE || wParam.Value == 0 || lParam.Value == 0 || !IsZoomed(hwnd) ||
            ((WINDOW_STYLE)GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & WINDOW_STYLE.WS_THICKFRAME) == 0)
        {
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        // Default handling replaces the proposed window rectangle with the client rectangle.
        ref RECT client = ref ((NCCALCSIZE_PARAMS*)lParam.Value)->rgrc.AsSpan()[0];
        RECT proposed = client;
        LRESULT result = DefSubclassProc(hwnd, message, wParam, lParam);
        if (TryGetTargetDpi(in proposed, out uint dpi))
        {
            int topInset = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            int expectedTop = proposed.top + topInset;
            if (expectedTop < client.bottom && client.top != expectedTop)
                client.top = expectedTop;
        }
        return result;
    }

    static bool TryGetTargetDpi(in RECT proposed, out uint dpi)
    {
        var monitor = MonitorFromRect(in proposed, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        if (!monitor.IsNull &&
            GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out _, out dpi) == HRESULT.S_OK && dpi != 0)
            return true;
        dpi = 0;
        return false;
    }
}
