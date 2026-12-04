using Porchlight.Core.Configuration;

namespace Porchlight.App;

// Both renderers observe the same UI-thread snapshot, including system theme changes
// while the terminal editor is open. An edit always starts from the latest snapshot.
internal sealed class TerminalAppearanceState
{
    internal TerminalAppearance Current { get; private set; } = TerminalAppearance.Default;
    internal event Action<TerminalAppearance>? Changed;

    internal void Apply(TerminalAppearance next)
    {
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(next);
    }
}
