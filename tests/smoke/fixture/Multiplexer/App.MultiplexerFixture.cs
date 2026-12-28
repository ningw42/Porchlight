using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.App;

internal static class LocalChassis
{
    internal static readonly TaskCompletionSource<ushort[]> Lookup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static Task<ushort[]> ReadAsync() => Lookup.Task;
}

public sealed partial class MainWindow
{
    partial void DeferFixtureSettings(ref Task<SettingsStore> load) => load = AfterRelease(load);

    async Task<SettingsStore> AfterRelease(Task<SettingsStore> load)
    {
        var fixture = (ScriptedMultiplexer)multiplexer!;
        var dispatcher = DispatcherQueue;
        fixture.DetectLaptop = () => dispatcher.EnqueueAsync(async () =>
        {
            var local = MachineGroups.Children.Cast<MachineSpaceGroup>().Single(group => group.Machine.IsLocal);
            var header = (FontIcon)local.FindName("LocalIcon");
            var badge = picker?.View.FindDescendant<FontIcon>(icon => icon.Name == "LocalExecutionIcon");
            if (header is not { Visibility: Visibility.Visible, Glyph: "\uE977" } ||
                badge is not { Visibility: Visibility.Visible, Glyph: "\uE977" })
                throw new InvalidOperationException("Expected PC icons in Spaces and Backstage while detection is pending");

            LocalChassis.Lookup.SetResult([9]);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (header.Glyph != "\uE7F8" || badge.Glyph != "\uE7F8")
            {
                if (timeout.IsCancellationRequested)
                    throw new InvalidOperationException("Spaces and the open Backstage picker did not both switch to laptop");
                await Task.Delay(10);
            }
        });
        fixture.HoverPicker = search => dispatcher.EnqueueAsync(() =>
        {
            var view = picker!.Value.View;
            var list = view.FindDescendant<ListView>()!;
            var panel = (ItemsStackPanel)list.ItemsPanelRoot;
            var hit = search ? (FrameworkElement)view.FindName("BackstageSearch")
                : (ListViewItem)list.ContainerFromIndex(panel.LastVisibleIndex);
            var area = search ? hit : list;
            var point = area.TransformToVisual(null).TransformPoint(new(area.ActualWidth / 2, area.ActualHeight - 1));
            view.TrackPointer(hit, view.XamlRoot.CoordinateConverter.ConvertLocalToScreen(point));
        });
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
