namespace Porchlight.Multiplexer.HerdrCore;

internal sealed record Agent(TerminalRef Target, ProgramIdentity Program, AgentStatus Status, InputRequest? RequestedInput);

internal sealed record AgentReport(AgentStatus? State = null, InputRequest? Kind = null, ulong? StatusMs = null,
    ulong Turn = 0, ulong? Seen = null);
