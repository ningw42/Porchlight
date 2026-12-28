using Microsoft.UI.Xaml;
using Porchlight.Multiplexer;

namespace Porchlight.App;

public partial class DesktopApp : Application
{
    Window? window;
    public DesktopApp() => InitializeComponent();

    // Throwaway branch: launch only through RexPrototype/run.py. No catalog or backend discovery.
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Environment.GetEnvironmentVariable("REX260_DIR") is not { } dir) { Exit(); return; }
        window = new RexExperiment(dir);
        window.Activate();
    }

    internal static partial Func<IMultiplexer> ParseMultiplexer(LaunchOptions options, IReadOnlyList<string> backendArgs);
}
