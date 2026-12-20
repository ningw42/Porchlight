using Porchlight.Multiplexer;

namespace Porchlight.App;

public partial class DesktopApp
{
    internal static partial Func<IMultiplexer> ParseMultiplexer(LaunchOptions options, IReadOnlyList<string> backendArgs)
    {
        if (backendArgs.Count != 0) throw new FormatException("Unknown launch option. See README.");
        return () => new ScriptedMultiplexer(Environment.GetEnvironmentVariable("PORCHLIGHT_MUX_FIXTURE"));
    }
}
