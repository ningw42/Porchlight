using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WorkspaceSelection
{
    // The strip loses its selection on the first signal. Keep the outgoing tab's
    // identity and slot until the second signal, even after releasing its viewer.
    sealed class TabExitTracker(TabSnapshot tab, SpaceSnapshot space, MachineSnapshot machine,
        TerminalSessionSnapshot pane, ViewerToken token, long revision)
    {
        public readonly TabId Tab = tab.Id;
        public readonly MachineId Machine = machine.Id, Executor = pane.ExecutionMachineId;
        public readonly TerminalSessionId Pane = pane.Id;
        public readonly ViewerToken Token = token;
        public SpaceId Space = space.Id;
        public LayoutNode Layout = tab.Layout;
        public LayoutNode? BeforePaneLoss;
        public int Slot = space.Tabs.IndexOf(tab);
        public SpaceId[] Order = [.. machine.Spaces.Select(s => s.Id)];
        public bool Accepted, Exited, Removed, Moved, ObservedEmpty, Released, Ended, StreamLost;
        public bool PaneFocused = true;
        public bool Pending => Accepted || Exited || Removed;
        public bool Follow { get; private set; } = true;
        public void Suppress() => Follow = false;

        public bool NeedsRenewal(MachineSnapshot? executor) =>
            executor?.DroppedRevision > revision || executor?.AddedRevision > revision;

        public bool Disowned(MultiplexerSnapshot snapshot) => Layout.Panes().Any(id =>
            snapshot.IsDisowned(id) || snapshot.FindBackstage(id) != null ||
            snapshot.FindPlacement(id) is { } placement && placement.Tab.Id != Tab);

        public void ObserveLive(MultiplexerSnapshot snapshot, MachineSnapshot owner, SpaceSnapshot destination,
            TabSnapshot live, bool closing)
        {
            if (Removed) Suppress(); // Even the same tab ID can recover before a later background prune.
            if (Pending || closing)
            {
                if (Space != destination.Id) Moved = true;
                if (Disowned(snapshot)) Suppress();
            }
            Space = destination.Id;
            Slot = destination.Tabs.IndexOf(live);
            Order = [.. owner.Spaces.Select(s => s.Id)];
            if (snapshot.FindPlacement(Pane)?.Tab.Id != Tab) BeforePaneLoss ??= Layout;
            else BeforePaneLoss = null;
            Layout = live.Layout;
        }

        public void ObserveRemoval(MachineSnapshot owner, SpaceSnapshot? remaining)
        {
            Removed = true;
            if (remaining == null) return;
            Order = [.. owner.Spaces.Select(s => s.Id)];
            ObservedEmpty |= remaining.Tabs.IsEmpty;
            if (ObservedEmpty && !remaining.Settling) Suppress();
        }

        public SpaceSnapshot? Neighbor(MultiplexerSnapshot snapshot)
        {
            int slot = Array.IndexOf(Order, Space);
            foreach (var id in Order.Skip(slot + 1).Concat(Order.Take(slot).Reverse()))
                if (snapshot.FindSpace(id) is { Tabs.IsEmpty: false } other && other.MachineId == Machine) return other;
            return null;
        }
    }

    TabExitTracker? exit;

    public WorkspaceTransition AttachmentEnded(ViewerToken token, AttachmentEnd end, bool paneFocused)
    {
        if (exit?.Token != token) return Finish();
        // In particular, a close already accepted before a stream failure still counts.
        Fold();
        if (exit is not { } current || current.Token != token || current.Ended) return Finish();
        EndViewer(current);
        current.PaneFocused = paneFocused;
        current.Exited = end.Kind == AttachmentEndKind.Exited;
        current.StreamLost = end.Kind is AttachmentEndKind.Unavailable or AttachmentEndKind.Disconnected;
        if (current.StreamLost && !current.Accepted || current.Exited && AwaitingCreatedSelection) current.Suppress();
        if (end.Message != null) notice = new NoticeTransition.Show(end.Message, NoticeScope.Workspace);
        Reconcile(Snapshot.FindMachine(current.Machine)!);
        return Finish();
    }

    public WorkspaceTransition ViewerHostingFailed(ViewerToken token, string message)
    {
        if (exit is { } current && current.Token == token && !current.Released)
        {
            // Failure to mount a cold pane does not cancel a close already sent for it.
            EndViewer(current);
            if (!IsClosingTab(current.Tab) && !current.Accepted) exit = null;
            notice = new NoticeTransition.Show(message);
        }
        return Finish();
    }

    void EndViewer(TabExitTracker current)
    {
        current.Ended = current.Released = true;
        Tab = null;
        Focus = null;
        viewer = new ViewerTransition.Clear();
    }

    void Reconcile(MachineSnapshot machine)
    {
        if (Space is { } key && Snapshot.FindSpace(key)?.MachineId != Machine) Space = null;
        if (exit is not { } current) return;
        var live = Snapshot.FindTab(current.Tab);
        var executor = Snapshot.FindMachine(current.Executor);
        if (live != null && Snapshot.FindSpace(live.SpaceId) is { } space && space.MachineId == Machine)
        {
            current.ObserveLive(Snapshot, machine, space, live, IsClosingTab(current.Tab));
            Space = current.Space;
            if (current.BeforePaneLoss != null)
            {
                if (IsClosingTab(current.Tab) || current.Accepted)
                {
                    Release(current);
                    return;
                }
                var sibling = current.BeforePaneLoss.FindSurvivingSibling(current.Pane, live.Layout) ?? live.Layout.FirstPane();
                Enter(machine.Id, space, live, sibling, focus: current.PaneFocused ? HandoffFocus.FromPane : HandoffFocus.None);
                return;
            }
            if (current.NeedsRenewal(executor) && !current.StreamLost && !current.Exited && !current.Accepted && !IsClosingTab(current.Tab))
                Enter(machine.Id, space, live, current.Pane, renew: true);
            else if (Tab != null) memory[machine.Id].Tabs[space.Id] = current.Tab;
            return;
        }

        Tab = null;
        Focus = null;
        if (AwaitingCreatedSelection || machine.Settling || executor?.State != MachineState.Connected || live != null)
            current.Suppress();
        // A still-live pane was unplaced, not closed. The disownment edge can last just one revision.
        if (current.Disowned(Snapshot))
        {
            current.Suppress();
            Release(current);
            return;
        }
        var remaining = Snapshot.FindSpace(current.Space);
        if (remaining?.MachineId != Machine) remaining = null;
        current.ObserveRemoval(machine, remaining);
        if (!current.Exited && !current.Accepted)
        {
            if (remaining == null) Release(current);
            return;
        }
        if (!current.Follow || current.Moved || remaining?.Settling == true)
        {
            Release(current);
            return;
        }
        var focus = current.Accepted || IsClosingTab(current.Tab) ? HandoffFocus.FromClose :
            current.PaneFocused ? HandoffFocus.FromPane : HandoffFocus.None;
        if (remaining is { Tabs.IsEmpty: false })
            Enter(machine.Id, remaining, remaining.Tabs[Math.Min(current.Slot, remaining.Tabs.Length - 1)], focus: focus);
        else if (current.Neighbor(Snapshot) is { } neighbor) Enter(machine.Id, neighbor, focus: focus);
        else
        {
            current.Suppress(); // A later background arrival cannot become a destination.
            Release(current);
        }
    }

    void Release(TabExitTracker current)
    {
        Tab = null;
        Focus = null;
        if (current.Released) return;
        current.Released = true;
        viewer = new ViewerTransition.Release();
    }
}
