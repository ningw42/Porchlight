using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed record WindowPresence(bool MainActive, bool AuxiliaryActive, bool MainMinimized,
    bool CoveredByBackstage, TerminalSessionId? ReadyPane)
{
    public TerminalSessionId? ReadyPane { get; } = ReadyPane != default(TerminalSessionId)
        ? ReadyPane : throw new ArgumentException(nameof(ReadyPane));
    public bool AppForeground => MainActive || (AuxiliaryActive && !MainMinimized);
    public TerminalSessionId? ViewedPane => CoveredByBackstage ? null : ReadyPane;
    public TerminalSessionId? WatchedPane => MainActive ? ViewedPane : null;
}
