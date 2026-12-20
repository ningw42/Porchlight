using Porchlight.Multiplexer;

namespace Porchlight.Core;

internal sealed record Agent(TerminalRef Target, string App, AgentStatus Status, InputRequest? RequestedInput, ulong? StatusMs);

internal sealed record AgentReport(AgentStatus? State = null, InputRequest? Kind = null, ulong? StatusMs = null,
    ulong Turn = 0, ulong? Seen = null);
