namespace Porchlight.Multiplexer.HerdrCore;

public sealed partial class HerdrCoreMultiplexer
{
    volatile TerminalDisplay? launchDisplay;

    public void SetLaunchDisplay(TerminalDisplay display)
    {
        ArgumentNullException.ThrowIfNull(display);
        launchDisplay = display.Cell == null ? display : display with { Cell = null };
    }

    public Task<CreateResult> CreateSpaceAsync(MachineId machineId, TerminalSessionId? sourceSessionId = null)
    {
        if (machineId == default) throw new ArgumentException("Expected a machine.", nameof(machineId));
        ValidateSource(sourceSessionId);
        return Create(machineId, null, sourceSessionId);
    }

    public Task<CreateResult> CreateTabAsync(SpaceId spaceId, TerminalSessionId? sourceSessionId = null)
    {
        if (spaceId == default) throw new ArgumentException("Expected a space.", nameof(spaceId));
        ValidateSource(sourceSessionId);
        return Create(null, spaceId, sourceSessionId);
    }

    static void ValidateSource(TerminalSessionId? sourceSessionId)
    {
        if (sourceSessionId is { } source && source == default)
            throw new ArgumentException("Expected a terminal session.", nameof(sourceSessionId));
    }

    async Task<CreateResult> Create(MachineId? machine, SpaceId? space, TerminalSessionId? source)
    {
        var display = launchDisplay;
        var connected = await SessionForMutationAsync().ConfigureAwait(false);
        if (connected == null) return new CreateResult.Disconnected();
        var hint = source is { } sessionId ? TryTarget(sessionId.Value, "session") : null;
        var result = await connected.CreateShellAsync(machine, space, hint, display).ConfigureAwait(false);
        if (result is CreateResult.Disconnected) await connected.GatewayEnded.ConfigureAwait(false);
        return result;
    }
}
