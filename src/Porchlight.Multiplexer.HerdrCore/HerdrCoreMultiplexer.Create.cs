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

    static (string MachineId, string LocalId)? TrySpace(SpaceId id)
    {
        int slash = id.Value.IndexOf('/');
        if (slash < 1 || slash == id.Value.Length - 1) return null;
        var machine = id.Value[..slash];
        return Machine.ValidId(machine) ? (machine, id.Value[(slash + 1)..]) : null;
    }

    async Task<CreateResult> Create(MachineId? machine, SpaceId? space, TerminalSessionId? source)
    {
        var display = launchDisplay;
        var connected = await SessionForMutationAsync().ConfigureAwait(false);
        if (connected == null) return new CreateResult.Disconnected();
        if (!connected.SupportsCreate) return new CreateResult.Failed("This core does not support terminal.run.");
        string machineId;
        string? localId = null;
        if (space is { } id)
        {
            if (TrySpace(id) is not { } target) return new CreateResult.Failed(CoreSession.MissingSpace);
            (machineId, localId) = target;
        }
        else if (machine is { } owner && Machine.ValidId(owner.Value)) machineId = owner.Value;
        else return new CreateResult.Failed(CoreSession.MissingMachine);

        var hint = source is { } sessionId ? TryTarget(sessionId.Value, "session") : null;
        var result = await connected.CreateShellAsync(machineId, localId, hint, display).ConfigureAwait(false);
        if (result is CreateResult.Disconnected) await connected.GatewayEnded.ConfigureAwait(false);
        return result;
    }
}
