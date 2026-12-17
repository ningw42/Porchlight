using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;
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

        // Drain queued UI work before each sweep, but never wait for finalizers on the UI thread.
        InspectSettings((window, page) => Record(command, window, page));
        if (command != "collect") return "ok";
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        return JsonSerializer.Serialize(new
        {
            windows = Counts(windows), pages = Counts(pages), navigatedAway = Counts(navigatedAway)
        });
    }

    static object Counts(List<WeakReference> refs) => new { total = refs.Count, alive = refs.Count(r => r.IsAlive) };

    static object? Field(object owner, string name) =>
        (owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(owner.GetType().Name, name)).GetValue(owner);

    // Keep the app's ownership path here and let only weak references escape the UI callback.
    static void InspectSettings(Action<Window?, object?> inspect)
    {
        var main = (Window)Field(Application.Current, "window")!;
        var done = new TaskCompletionSource();
        if (!main.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            try
            {
                var settings = (Window?)Field(main, "settingsWindow");
                var root = (FrameworkElement?)settings?.Content;
                var frame = (Frame?)root?.FindName("CategoryPage");
                inspect(settings, frame?.Content);
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        })) throw new InvalidOperationException("Main dispatcher stopped");
        done.Task.GetAwaiter().GetResult();
    }

    void Record(string command, Window? settings, object? page)
    {
        if (command is "closed" or "collect")
        {
            if (settings != null) throw new InvalidOperationException("MainWindow still holds Settings");
            return;
        }
        if (command.Split(' ') is not [var action, var category] || action is not ("current" or "leaving"))
            throw new InvalidOperationException($"Unknown probe command: {command}");
        if (settings == null || page == null) throw new InvalidOperationException("No open Settings page");
        if (page.GetType().Name != category + "SettingsPage")
            throw new InvalidOperationException($"Expected {category}, found {page.GetType().Name}");
        if (action == "leaving") navigatedAway.Add(new(page));
        else
        {
            windows.Add(new(settings));
            pages.Add(new(page));
        }
    }
}
