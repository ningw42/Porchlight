#nullable enable
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

// Loaded only by PreviewLifetime in its own fixture child, never by the normal app or memory soak.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class StartupHook
{
    public static void Initialize()
    {
        var name = Environment.GetEnvironmentVariable("PORCHLIGHT_TEST_GC_EVENT");
        if (string.IsNullOrEmpty(name) || !OperatingSystem.IsWindows()) return;
        var statusPath = Environment.GetEnvironmentVariable("PORCHLIGHT_TEST_GC_STATUS");
        new Thread(() => RunLoop(name, statusPath)) { IsBackground = true, Name = "Fixture GC requests" }.Start();
    }

    static void RunLoop(string name, string? statusPath)
    {
        using var sweep = EventWaitHandle.OpenExisting(name);
        using var sweepDone = EventWaitHandle.OpenExisting(name + "-done");
        EventWaitHandle? track = null;
        EventWaitHandle? trackDone = null;
        if (EventWaitHandle.TryOpenExisting(name + "-track", out var openedTrack) &&
            EventWaitHandle.TryOpenExisting(name + "-track-done", out var openedTrackDone))
        {
            track = openedTrack;
            trackDone = openedTrackDone;
        }
        try
        {
            var tracked = new List<WeakReference>();
            WaitHandle[] waits = track != null ? [sweep, track] : [sweep];
            while (true)
            {
                int index = WaitHandle.WaitAny(waits);
                if (index == 0)
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    WriteStatus(statusPath, tracked, "");
                    sweepDone.Set();
                }
                else
                {
                    string error = TrackOpenSettingsWindow(tracked);
                    WriteStatus(statusPath, tracked, error);
                    trackDone!.Set();
                }
            }
        }
        finally
        {
            track?.Dispose();
            trackDone?.Dispose();
        }
    }

    // Isolated in a NoInlining method so the temporary strong reference cannot stay rooted on RunLoop's stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string TrackOpenSettingsWindow(List<WeakReference> tracked)
    {
        try
        {
            var (_, mainWindow) = FindMainWindow();
            if (mainWindow == null) return "MainWindow was null";
            var settingsWindow = mainWindow.GetType()
                .GetField("settingsWindow", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(mainWindow);
            if (settingsWindow == null)
                return "settingsWindow field was null while Settings was open";
            foreach (var existing in tracked)
            {
                if (ReferenceEquals(existing.Target, settingsWindow))
                    return "";
            }
            tracked.Add(new WeakReference(settingsWindow, trackResurrection: false));
            return "";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WriteStatus(string? statusPath, List<WeakReference> tracked, string error)
    {
        if (string.IsNullOrEmpty(statusPath)) return;
        var (appAssembly, mainWindow) = FindMainWindow();
        int attached = -1;
        bool mainOnly = false;
        int closedHandlers = -1;
        string inspectError = error;
        try
        {
            if (mainWindow != null)
            {
                var appTheme = mainWindow.GetType()
                    .GetField("appTheme", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(mainWindow);
                if (appTheme?.GetType().GetField("attached", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(appTheme) is IList list)
                {
                    attached = list.Count;
                    if (list.Count == 1 && list[0] is { } item)
                    {
                        var firstWindow = item.GetType().GetField("Item1")?.GetValue(item);
                        mainOnly = ReferenceEquals(firstWindow, mainWindow);
                    }
                }
                if (appAssembly != null)
                    closedHandlers = CountAppThemeClosedHandlers(tracked, appAssembly);
            }
        }
        catch (Exception ex)
        {
            if (string.IsNullOrEmpty(inspectError))
                inspectError = $"{ex.GetType().Name}: {ex.Message}";
        }
        File.WriteAllText(statusPath,
            $"tracked={tracked.Count}\nattached={attached}\nmainOnly={mainOnly}\nclosedHandlers={closedHandlers}\nerror={inspectError}\n");
    }

    static (Assembly? AppAssembly, object? MainWindow) FindMainWindow()
    {
        var appAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "Porchlight", StringComparison.Ordinal));
        var appType = appAssembly?.GetType("Porchlight.App.DesktopApp");
        var app = appType?.BaseType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        var mainWindow = appType?.GetField("window", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(app);
        return (appAssembly, mainWindow);
    }

    static int CountAppThemeClosedHandlers(List<WeakReference> tracked, Assembly appAssembly)
    {
        var appThemeType = appAssembly.GetType("Porchlight.App.AppTheme");
        var windowType = appAssembly.GetType("Porchlight.App.SettingsWindow")?.BaseType;
        var winuiAssembly = windowType?.Assembly;
        var windowMethods = winuiAssembly?.GetType("ABI.Microsoft.UI.Xaml.IWindowMethods");
        var closedTable = windowMethods?.GetProperty("_Closed", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null);
        if (closedTable == null || windowType == null || appThemeType == null) return -1;

        var tryGetValue = closedTable.GetType().GetMethod("TryGetValue");
        var innerField = windowType.GetField("_inner", BindingFlags.Instance | BindingFlags.NonPublic);
        var objRefField = windowType.GetField("___objRef_global__Microsoft_UI_Xaml_IWindow", BindingFlags.Instance | BindingFlags.NonPublic);
        if (tryGetValue == null) return -1;

        int count = 0;
        foreach (var weak in tracked)
        {
            var win = weak.Target;
            if (win == null) continue;
            object? eventSource = null;
            foreach (var key in new[] { win, innerField?.GetValue(win), objRefField?.GetValue(win) })
            {
                if (key == null) continue;
                var args = new object?[] { key, null };
                if (tryGetValue.Invoke(closedTable, args) is true && args[1] != null)
                {
                    eventSource = args[1];
                    break;
                }
            }
            if (eventSource == null) continue;

            var stateField = FindFieldInHierarchy(eventSource.GetType(), "_state");
            var weakState = stateField?.GetValue(eventSource);
            var tryGetTarget = weakState?.GetType().GetMethod("TryGetTarget");
            if (tryGetTarget == null) continue;
            var targetArgs = new object?[] { null };
            if (tryGetTarget.Invoke(weakState, targetArgs) is not true || targetArgs[0] is not { } state) continue;

            var invokeField = FindFieldInHierarchy(state.GetType(), "targetDelegate");
            if (invokeField?.GetValue(state) is not Delegate multicast) continue;
            foreach (var d in multicast.GetInvocationList())
            {
                if (IsAppThemeDelegate(d, appThemeType)) count++;
            }
        }
        return count;
    }

    static FieldInfo? FindFieldInHierarchy(Type? type, string name)
    {
        for (var t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            var field = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (field != null) return field;
        }
        return null;
    }

    static bool IsAppThemeDelegate(Delegate d, Type appThemeType)
    {
        var declaring = d.Method.DeclaringType;
        while (declaring != null)
        {
            if (declaring == appThemeType) return true;
            declaring = declaring.DeclaringType;
        }
        return false;
    }
}
