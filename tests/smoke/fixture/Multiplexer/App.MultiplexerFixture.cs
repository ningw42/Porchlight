using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    partial void DeferFixtureSettings(ref Task<SettingsStore> load) => load = AfterRelease(load);

    async Task<SettingsStore> AfterRelease(Task<SettingsStore> load)
    {
        var fixture = (ScriptedMultiplexer)multiplexer!;
        var dispatcher = DispatcherQueue;
        fixture.ToggleSystemTheme = () => dispatcher.EnqueueAsync(async () =>
        {
            // Exercise the real ActualThemeChanged subscription in System mode
            // without changing the user's Windows personalization settings.
            if (settingsCoordinator?.Mode != ColorMode.System) throw new InvalidOperationException("Expected System mode");
            var root = (FrameworkElement)Content;
            var next = root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(FrameworkElement sender, object args)
            {
                if (sender.ActualTheme == next) changed.TrySetResult();
            }
            root.ActualThemeChanged += Observe;
            try
            {
                root.RequestedTheme = next;
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally { root.ActualThemeChanged -= Observe; }
        });
        await fixture.SettingsGate.Task;
        return await load;
    }
}

public partial class DesktopApp
{
    internal static partial Func<IMultiplexer> ParseMultiplexer(LaunchOptions options, IReadOnlyList<string> backendArgs)
    {
        if (backendArgs.Count != 0) throw new FormatException("Unknown launch option. See build-and-run.md.");
        return () => new ScriptedMultiplexer(Environment.GetEnvironmentVariable("PORCHLIGHT_MUX_FIXTURE"),
            options.Machine, options.Select);
    }
}
