using Porchlight.Core;

namespace Porchlight.Multiplexer.HerdrCore;

public sealed partial class HerdrCoreMultiplexer
{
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
        var connected = await SessionForMutationAsync().ConfigureAwait(false);
        if (connected == null) return new CreateResult.Disconnected();
        if (!connected.SupportsCreate) return new CreateResult.Failed("This core does not support terminal.run.");
        string machineId;
        string? localId = null;
        if (space is { } id)
        {
            if (TrySpace(id) is not { } target) return new CreateResult.Failed(ShellLaunch.MissingSpace);
            (machineId, localId) = target;
        }
        else if (machine is { } owner && Machine.ValidId(owner.Value)) machineId = owner.Value;
        else return new CreateResult.Failed(ShellLaunch.MissingMachine);

        var hint = source is { } sessionId ? TryTarget(sessionId.Value, "session") : null;
        var launch = await connected.CreateShellAsync(machineId, localId, hint).ConfigureAwait(false);
        if (launch is ShellLaunch.Placed placed)
            return new CreateResult.Created(SpaceIdOf(new(machineId), placed.SpaceId), TabIdOf(placed.Target));
        if (launch is ShellLaunch.Failed failed) return new CreateResult.Failed(failed.Message);

        // Core releases pending RPCs before flushing the final catalog. Wait for its
        // publication, not for renderers or adapter disposal.
        await connected.GatewayEnded.ConfigureAwait(false);
        return new CreateResult.Disconnected();
    }
}
