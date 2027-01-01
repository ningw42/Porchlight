using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using static Windows.Win32.PInvoke;
using static Windows.Win32.UI.Input.KeyboardAndMouse.VIRTUAL_KEY;

namespace Porchlight.App;

// One hook per dispatcher thread; the registrations also root their windows until Closing.
internal sealed class WindowShortcutHook : IDisposable
{
    static readonly HOOKPROC Callback = OnGetMessage;
    [ThreadStatic] static List<WindowShortcutHook>? windows;
    [ThreadStatic] static UnhookWindowsHookExSafeHandle? hook;
    [ThreadStatic] static bool dispatching;

    readonly Window window;
    readonly HWND hwnd;
    readonly WindowShortcuts shortcuts;

    public WindowShortcutHook(Window window, WindowShortcuts shortcuts)
    {
        this.window = window;
        this.shortcuts = shortcuts;
        hwnd = (HWND)WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (hook == null)
        {
            var handle = SetWindowsHookEx(WINDOWS_HOOK_ID.WH_GETMESSAGE, Callback, null, GetCurrentThreadId());
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            hook = handle;
        }
        (windows ??= []).Add(this);
    }

    public void Dispose()
    {
        if (windows == null || !windows.Remove(this) || windows.Count != 0) return;
        hook!.Dispose();
        hook = null;
    }

    static unsafe LRESULT OnGetMessage(int code, WPARAM removal, LPARAM data)
    {
        var next = CallNextHookEx(default(HHOOK), code, removal, data);
        if (code < 0 || removal.Value != (uint)PEEK_MESSAGE_REMOVE_TYPE.PM_REMOVE || dispatching || windows == null)
            return next;
        var msg = (MSG*)data.Value;
        if (msg->message is not (WM_KEYDOWN or WM_SYSKEYDOWN)) return next;

        dispatching = true;
        try
        {
            foreach (var target in windows)
            {
                if (msg->hwnd != target.hwnd && !IsChild(target.hwnd, msg->hwnd)) continue;
                var root = target.window.Content.XamlRoot;
                if (root == null || VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip)) break;

                var gesture = new KeyGesture((ushort)msg->wParam.Value, Modifiers(), (msg->lParam.Value & (1 << 30)) != 0);
                // Suppress before TranslateMessage, even if a matched action throws mid-update.
                var keydown = msg->message;
                msg->message = WM_NULL;
                if (target.shortcuts.HandleKey(gesture) == KeyDisposition.PassThrough) msg->message = keydown;
                break;
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        finally { dispatching = false; }
        return next;
    }

    internal static RawKeyModifiers Modifiers()
    {
        var raw = RawKeyModifiers.None;
        if (GetKeyState((int)VK_LCONTROL) < 0) raw |= RawKeyModifiers.LeftControl;
        if (GetKeyState((int)VK_RCONTROL) < 0) raw |= RawKeyModifiers.RightControl;
        if (GetKeyState((int)VK_LMENU) < 0) raw |= RawKeyModifiers.LeftAlt;
        if (GetKeyState((int)VK_RMENU) < 0) raw |= RawKeyModifiers.RightAlt;
        if (GetKeyState((int)VK_SHIFT) < 0) raw |= RawKeyModifiers.Shift;
        if (GetKeyState((int)VK_LWIN) < 0 || GetKeyState((int)VK_RWIN) < 0) raw |= RawKeyModifiers.Win;
        return raw;
    }
}
