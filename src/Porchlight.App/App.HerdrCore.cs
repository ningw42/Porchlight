using Porchlight.Multiplexer;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.App;

public partial class DesktopApp
{
    internal static partial Func<IMultiplexer> ParseMultiplexer(LaunchOptions options, IReadOnlyList<string> backendArgs)
    {
        const string prefix = "--pipe=";
        string? pipe = null;
        foreach (var arg in backendArgs)
        {
            if (!arg.StartsWith(prefix, StringComparison.Ordinal)) throw new FormatException("Unknown launch option. See build-and-run.md.");
            pipe = arg[prefix.Length..];
        }
        return () => HerdrCoreMultiplexer.Open(new(pipe, options.Machine, options.Select));
    }
}
