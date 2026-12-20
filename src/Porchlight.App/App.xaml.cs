using Microsoft.UI.Xaml;
using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;
using System.Diagnostics;

namespace Porchlight.App;

public partial class DesktopApp : Application
{
    MainWindow? window;
    public DesktopApp() => InitializeComponent();
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var options = commandLine.Where(arg => !arg.Equals("-Embedding", StringComparison.OrdinalIgnoreCase) &&
            !arg.StartsWith("----AppNotificationActivated:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (options.Length != commandLine.Length && TryRelaunch(options))
        {
            Exit();
            return;
        }
        window = new MainWindow();
        window.Activate();
        window.Initialize(options);
    }

    internal static IMultiplexer OpenMultiplexer(LaunchOptions options) =>
        HerdrCoreMultiplexer.Open(new(options.Pipe, options.Machine, options.Select));

    static bool TryRelaunch(string[] options)
    {
        try
        {
            // The SDK reads the OS command line, not LaunchOptions. A marked process consumes
            // its first toast click as a cold activation, even if it belongs to a new session.
            if (Environment.ProcessPath is not { } executable) return false;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (var option in options) start.ArgumentList.Add(option);
            using var fresh = Process.Start(start);
            return fresh != null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
