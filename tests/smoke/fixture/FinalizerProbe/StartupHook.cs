using System.IO.Pipes;
using System.Reflection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

// Loaded only by PreviewLifetime in its own fixture child, never by the normal app or memory soak.
internal static class StartupHook
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("PORCHLIGHT_TEST_GC_PIPE") is not { } name) return;
        new Thread(() => Run(name)) { IsBackground = true, Name = "Fixture GC requests" }.Start();
    }

    static void Run(string name)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        pipe.Connect(5000);
        using var reader = new StreamReader(pipe);
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        var probe = new SettingsProbe();
        while (reader.ReadLine() is { } command)
        {
            try { writer.WriteLine(probe.Execute(command)); }
            catch (Exception ex) { writer.WriteLine("error: " + ex.GetBaseException().Message); return; }
        }
    }
}

internal sealed class SettingsProbe
{
    readonly List<WeakReference> windows = [], pages = [], navigatedAway = [];

    public string Execute(string command)
    {
        if (command == "reset")
        {
            windows.Clear(); pages.Clear(); navigatedAway.Clear();
            return "ok";
        }

        var main = (Window)Field(Application.Current, "window")!;
        // Drain queued UI work before each sweep, but never wait for finalizers on the UI thread.
        OnUI(main, () => Inspect(main, command));
        if (command != "collect") return "ok";
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        return $"{Survivors(windows)} windows, {Survivors(pages)} current pages, {Survivors(navigatedAway)} navigated away";
    }

    static object? Field(object owner, string name) =>
        (owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(owner.GetType().Name, name)).GetValue(owner);

    static void OnUI(Window main, Action action)
    {
        var done = new TaskCompletionSource();
        if (!main.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            try { action(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        })) throw new InvalidOperationException("Main dispatcher stopped");
        done.Task.GetAwaiter().GetResult();
    }

    void Inspect(Window main, string command)
    {
        var settings = (Window?)Field(main, "settingsWindow");
        if (command is "closed" or "collect")
        {
            if (settings != null) throw new InvalidOperationException("MainWindow still holds Settings");
            return;
        }
        if (settings == null) throw new InvalidOperationException("No open Settings window");
        var frame = (Frame)((FrameworkElement)settings.Content).FindName("CategoryPage");
        var page = frame.Content;
        var expected = command == "leaving" ? "Terminal" : command;
        if (page.GetType().Name != expected + "SettingsPage")
            throw new InvalidOperationException($"Expected {expected}, found {page.GetType().Name}");
        if (command == "leaving") navigatedAway.Add(new(page));
        else
        {
            windows.Add(new(settings));
            pages.Add(new(page));
        }
    }

    static string Survivors(List<WeakReference> refs) => $"{refs.Count(r => r.IsAlive)}/{refs.Count}";
}
