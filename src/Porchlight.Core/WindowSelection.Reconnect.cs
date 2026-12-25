using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WindowSelection
{
    readonly HashSet<MachineId> reconnecting = [];
    (MachineId Machine, NoticeTransition.Show Notice)? reconnectNotice;

    public bool HasReconnectNotice => reconnectNotice != null;

    public bool IsReconnectingMachine(MachineId machineId) => reconnecting.Contains(machineId);
    public bool CanReconnectMachine(MachineId machineId) => multiplexer != null && Snapshot.Connection == ConnectionState.Connected &&
        Snapshot.FindMachine(machineId)?.IsReconnectEligible == true && !IsReconnectingMachine(machineId);

    public WindowTransition BeginReconnectMachine(MachineId machineId)
    {
        if (CanReconnectMachine(machineId))
        {
            if (reconnectNotice is { } prior && prior.Machine == machineId)
                notice = new NoticeTransition.Clear(prior.Notice.Message);
            reconnecting.Add(machineId);
            _ = CompleteReconnect(machineId);
        }
        return Finish();
    }

    async Task CompleteReconnect(MachineId machineId)
    {
        TerminalViewToken? priorLoss = exit is { StreamLost: true } ? exit.Token : null;
        var result = await multiplexer!.ReconnectMachineAsync(machineId).ConfigureAwait(false);
        Post(() =>
        {
            if (result is ReconnectResult.Disconnected) reconnecting.Clear();
            else reconnecting.Remove(machineId);
            // Keep a newer pane failure visible, but allow a deliberate retry after the loss.
            if (exit is { StreamLost: true } && exit.Token != priorLoss) return;
            if (result is ReconnectResult.Failed failed)
            {
                var refusal = new NoticeTransition.Show(failed.Message);
                reconnectNotice = (machineId, refusal);
                notice = refusal;
            }
        });
    }
}
