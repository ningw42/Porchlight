using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace Porchlight.App;

// Corrects WinUI's maximized WM_NCCALCSIZE top inset when ExtendsContentIntoTitleBar is active,
// using the target monitor's DPI rather than the primary display's system metrics.
internal static class TitleBarFrame
{
    const uint WM_NCDESTROY = 0x0082;
    const uint WM_NCCALCSIZE = 0x0083;
    const int GWL_STYLE = -16;
    const int WS_THICKFRAME = 0x00040000;
    const uint MONITOR_DEFAULTTONEAREST = 2;
    const int MDT_EFFECTIVE_DPI = 0;
    const int SM_CYSIZEFRAME = 33;
    const int SM_CXPADDEDBORDER = 92;
    const nuint SubclassId = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint subclassId, nuint refData);

    static readonly SubclassProc Callback = OnWindowMessage;

    internal static void Attach(Window window)
    {
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (hwnd == 0 || !SetWindowSubclass(hwnd, Callback, SubclassId, 0)) return;
        window.Closed += OnClosed;

        void OnClosed(object sender, WindowEventArgs args)
        {
            window.Closed -= OnClosed;
            RemoveWindowSubclass(hwnd, Callback, SubclassId);
        }
    }

    static unsafe nint OnWindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint subclassId, nuint refData)
    {
        if (message == WM_NCDESTROY)
        {
            RemoveWindowSubclass(hwnd, Callback, subclassId);
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        if (message != WM_NCCALCSIZE || wParam == 0 || lParam == 0 ||
            !IsZoomed(hwnd) || (GetWindowLongW(hwnd, GWL_STYLE) & WS_THICKFRAME) == 0)
        {
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        Rect proposed = *(Rect*)lParam;
        nint result = DefSubclassProc(hwnd, message, wParam, lParam);
        uint dpi = ResolveTargetDpi(hwnd, in proposed);
        if (dpi != 0)
        {
            int topInset = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            int expectedTop = proposed.Top + topInset;
            Rect* client = (Rect*)lParam;
            if (expectedTop < client->Bottom && client->Top != expectedTop)
                client->Top = expectedTop;
        }
        return result;
    }

    static uint ResolveTargetDpi(nint hwnd, in Rect proposed)
    {
        nint monitor = MonitorFromRect(in proposed, MONITOR_DEFAULTTONEAREST);
        if (monitor != 0 && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out _, out uint dpiY) == 0 && dpiY != 0)
            return dpiY;
        return GetDpiForWindow(hwnd);
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint subclassId, nuint refData);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint subclassId);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    static extern nint MonitorFromRect(in Rect rect, uint flags);

    [DllImport("shcore.dll", ExactSpelling = true)]
    static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", ExactSpelling = true)]
    static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
