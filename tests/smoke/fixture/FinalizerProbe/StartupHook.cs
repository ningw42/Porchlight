// Loaded only by PreviewLifetime in its own fixture child, never by the normal app or memory soak.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class StartupHook
{
    public static void Initialize()
    {
        var name = Environment.GetEnvironmentVariable("PORCHLIGHT_TEST_GC_EVENT");
        if (string.IsNullOrEmpty(name) || !OperatingSystem.IsWindows()) return;
        new Thread(() =>
        {
            using var request = EventWaitHandle.OpenExisting(name);
            using var done = EventWaitHandle.OpenExisting(name + "-done");
            while (request.WaitOne())
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                done.Set();
            }
        }) { IsBackground = true, Name = "Fixture GC requests" }.Start();
    }
}
