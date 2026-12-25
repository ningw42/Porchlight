using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WindowSelection
{
    readonly HashSet<MachineId> reconnecting = [];
    (MachineId Machine, string Message)? reconnectNotice;

    public bool IsReconnectingMachine(MachineId machineId) => reconnecting.Contains(machineId);
    public bool CanReconnectMachine(MachineId machineId) => multiplexer != null && Snapshot.Connection == ConnectionState.Connected &&
        Snapshot.FindMachine(machineId)?.IsReconnectEligible == true && !IsReconnectingMachine(machineId);

    public WindowTransition BeginReconnectMachine(MachineId machineId)
    {
        if (CanReconnectMachine(machineId))
        {
            if (reconnectNotice is { } prior && prior.Machine == machineId)
            {
                notice = new NoticeTransition.Clear(prior.Message);
                reconnectNotice = null;
            }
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
            if (result is ReconnectResult.Disconnected) reconnecting.Clear();
            else reconnecting.Remove(machineId);
            if (result is ReconnectResult.Failed failed)
            {
                reconnectNotice = (machineId, failed.Message);
                notice = new NoticeTransition.Show(failed.Message);
            }
        });
    }
}
