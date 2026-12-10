using Porchlight.Core.Configuration;

namespace Porchlight.App;

// Both renderers observe the same UI-thread snapshot, including system theme changes
// while the terminal editor is open. An edit always starts from the latest snapshot.
internal sealed class TerminalOptionsState
{
    internal TerminalOptions Current { get; private set; } = TerminalOptions.Default;
    internal event Action<TerminalOptions>? Changed;

    internal void Apply(TerminalOptions next)
    {
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(next);
    }
}
