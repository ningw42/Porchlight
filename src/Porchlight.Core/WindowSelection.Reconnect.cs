using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WindowSelection
{
    readonly HashSet<MachineId> reconnecting = [];
    (MachineId Machine, string Message)? reconnectNotice;

    void ExpireReconnectNotice(MultiplexerSnapshot next)
    {
        if (reconnectNotice is not { } refusal) return;
        // Removal can explain a refusal. Keep it until the route returns or health changes.
        bool Changed(MachineId id) => next.FindMachine(id) is { } current &&
            (Snapshot.FindMachine(id) is not { } prior || current.State != prior.State || current.OfflineGuidance != prior.OfflineGuidance);
        if (Changed(refusal.Machine) || Machine is { } selected && Changed(selected)) ClearNotice(refusal.Message);
    }

    public bool IsReconnectingMachine(MachineId machineId) => reconnecting.Contains(machineId);
    public bool CanReconnectMachine(MachineId machineId) => multiplexer != null && Snapshot.Connection == ConnectionState.Connected &&
        Snapshot.FindMachine(machineId)?.IsReconnectEligible == true && !IsReconnectingMachine(machineId);

    public WindowTransition BeginReconnectMachine(MachineId machineId)
    {
        if (CanReconnectMachine(machineId))
        {
            if (reconnectNotice is { } prior && prior.Machine == machineId)
                ClearNotice(prior.Message);
            reconnecting.Add(machineId);
            _ = CompleteReconnect(machineId);
        }
        return Finish();
    }

    async Task CompleteReconnect(MachineId machineId)
    {
        var result = await multiplexer!.ReconnectMachineAsync(machineId).ConfigureAwait(false);
        Post(() =>
        {
            reconnecting.Remove(machineId);
            if (result is ReconnectResult.Failed failed) ShowNotice(failed.Message, reconnect: machineId);
        });
    }
}
