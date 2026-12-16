# Count the terminal renderer's own threads, not unrelated WinUI or GPU worker threads.
Add-Type @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class ViewerRendererThreads {
    [DllImport("kernel32")] static extern SafeWaitHandle OpenThread(uint access, bool inherit, int id);
    [DllImport("kernel32")] static extern int GetThreadDescription(SafeWaitHandle thread, out IntPtr name);
    [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr ptr);
    public static int Count(Process viewer) {
        viewer.Refresh();
        int count = 0;
        foreach (ProcessThread thread in viewer.Threads) {
            using (thread)
            using (var handle = OpenThread(0x0800, false, thread.Id)) { // THREAD_QUERY_LIMITED_INFORMATION
                if (handle.IsInvalid || GetThreadDescription(handle, out var name) < 0) continue;
                try { if (Marshal.PtrToStringUni(name) == "Rendering Output Thread") ++count; }
                finally { LocalFree(name); }
            }
        }
        return count;
    }
}
'@
