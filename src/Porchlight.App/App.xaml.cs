using Microsoft.UI.Xaml;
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
        if (options.Length != commandLine.Length)
        {
            // The SDK reads the OS command line, not LaunchOptions. A marked process consumes
            // its first toast click as a cold activation, even if it belongs to a new session.
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (var option in options) start.ArgumentList.Add(option);
            using var fresh = Process.Start(start);
            Exit();
            return;
        }
        window = new MainWindow();
        window.Activate();
        window.Initialize(options);
    }
}
