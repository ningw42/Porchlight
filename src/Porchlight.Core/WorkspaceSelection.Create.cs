using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WorkspaceSelection
{
    sealed record Creation(MachineId? Machine, SpaceId? Space);
    Creation? creation;
    string? creationNotice;
    bool slowNotice;
    public bool IsCreating => creation != null;
    public bool AwaitingCreatedSelection { get; private set; }

    bool CanCreateOn(MachineId machine) => multiplexer != null && !IsCreating && Snapshot.Connection == ConnectionState.Connected &&
        Snapshot.FindMachine(machine)?.State == MachineState.Connected;

    public bool CanCreateSpace(MachineId machine) => Snapshot.Capabilities.CanCreateSpace && CanCreateOn(machine);
    public bool CanCreateTab(SpaceId space) => Snapshot.Capabilities.CanCreateTab &&
        Snapshot.FindSpace(space) is { } target && CanCreateOn(target.MachineId);

    public WorkspaceTransition BeginCreateSpace(MachineId machine)
    {
        if (CanCreateSpace(machine)) Begin(new(machine, null));
        return Finish();
    }

    public WorkspaceTransition BeginCreateTab(SpaceId space)
    {
        if (CanCreateTab(space)) Begin(new(null, space));
        return Finish();
    }

    void Begin(Creation pending)
    {
        CancelStartup();
        creation = pending;
        AwaitingCreatedSelection = true;
        if (exit != null && (exit.Pending || IsClosingTab(exit.Tab))) exit.Suppress();
        var launch = pending.Machine is { } machine ? multiplexer!.CreateSpaceAsync(machine, Focus)
            : multiplexer!.CreateTabAsync(pending.Space!.Value, Focus);
        if (!launch.IsCompleted) creationFeedbackDeadline.TryArm(FeedbackWait);
        _ = CompleteLaunch(launch);
    }

    async Task CompleteLaunch(Task<CreateResult> launch)
    {
        var result = await launch.ConfigureAwait(false);
        Post(() => Created(result));
    }

    void Created(CreateResult result)
    {
        var pending = creation!;
        creation = null;
        if (!AwaitingCreatedSelection) return;
        DisarmCreation();
        if (result is CreateResult.Failed failed)
            notice = new NoticeTransition.Show(creationNotice = failed.Message);
        else if (result is CreateResult.Created created && Snapshot.FindTab(created.TabId) is { } tab &&
            tab.SpaceId == created.SpaceId && Snapshot.FindSpace(created.SpaceId) is { } space &&
            (pending.Machine is { } owner ? space.MachineId == owner : space.Id == pending.Space))
            Enter(space.MachineId, space, tab, tab.Layout.FirstPane(), expandMachine: pending.Machine);
        else notice = new NoticeTransition.Clear(CreationSlowNotice);
    }

    void DisarmCreation()
    {
        creationFeedbackDeadline.Cancel();
        slowNotice = false;
        creationNotice = null;
        AwaitingCreatedSelection = false;
    }
}
