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
        public SpaceId Space { get; private set; } = space.Id;
        public int Slot { get; private set; } = space.Tabs.IndexOf(tab);
        public LayoutNode? BeforePaneLoss { get; private set; }
        LayoutNode layout = tab.Layout;
        SpaceId[] order = [.. machine.Spaces.Select(s => s.Id)];
        bool removed, observedEmpty;

        enum ViewerState { Active, Retiring, Ended, Exited, StreamLost }
        ViewerState viewer;
        public bool Active => viewer == ViewerState.Active;
        public bool StreamLost => viewer == ViewerState.StreamLost;
        public bool Exited => viewer == ViewerState.Exited;
        public HandoffFocus PaneFocus { get; private set; } = HandoffFocus.FromPane;
        public bool Accepted { get; private set; }
        public bool Pending => Accepted || Exited || removed;
        public bool Follow { get; private set; } = true;
        public void Suppress() => Follow = false;

        public bool TryRelease()
        {
            if (!Active) return false;
            viewer = ViewerState.Retiring;
            return true;
        }

        public bool TryFailHosting()
        {
            if (!Active) return false;
            viewer = ViewerState.Ended;
            return true;
        }

        public bool TryEndAttachment(AttachmentEndKind kind, bool focused, bool creating)
        {
            if (!Active && viewer != ViewerState.Retiring) return false;
            viewer = kind switch {
                AttachmentEndKind.Detached => ViewerState.Ended,
                AttachmentEndKind.Exited => ViewerState.Exited,
                _ => ViewerState.StreamLost
            };
            PaneFocus = focused ? HandoffFocus.FromPane : HandoffFocus.None;
            if (StreamLost && !Accepted || Exited && creating) Suppress();
            return true;
        }

        public void CloseCompleted(CloseResult result, MultiplexerSnapshot snapshot)
        {
            if (result is CloseResult.Accepted) Accepted = true;
            // Suppression belongs to the refused attempt, not to a later independent exit.
            else if (result is CloseResult.Failed && !Pending && Active &&
                snapshot.FindPlacement(Pane)?.Tab.Id == Tab) Follow = true;
        }

        public bool NeedsRenewal(MachineSnapshot? executor) =>
            executor?.DroppedRevision > revision || executor?.AddedRevision > revision;

        public bool Disowned(MultiplexerSnapshot snapshot) => layout.Panes().Any(id =>
            snapshot.IsDisowned(id) || snapshot.FindBackstage(id) != null ||
            snapshot.FindPlacement(id) is { } placement && placement.Tab.Id != Tab);

        public void ObserveLive(MultiplexerSnapshot snapshot, MachineSnapshot owner, SpaceSnapshot destination,
            TabSnapshot live, bool closing)
        {
            if (removed || (Pending || closing) && (Space != destination.Id || Disowned(snapshot))) Suppress();
            Space = destination.Id;
            Slot = destination.Tabs.IndexOf(live);
            order = [.. owner.Spaces.Select(s => s.Id)];
            if (snapshot.FindPlacement(Pane)?.Tab.Id != Tab) BeforePaneLoss ??= layout;
            else BeforePaneLoss = null;
            layout = live.Layout;
        }

        public void ObserveRemoval(MachineSnapshot owner, SpaceSnapshot? remaining)
        {
            removed = true;
            if (remaining == null) return;
            order = [.. owner.Spaces.Select(s => s.Id)];
            observedEmpty |= remaining.Tabs.IsEmpty;
            if (observedEmpty && !remaining.Settling) Suppress();
        }

        public SpaceSnapshot? Neighbor(MultiplexerSnapshot snapshot)
        {
            int slot = Array.IndexOf(order, Space);
            foreach (var id in order.Skip(slot + 1).Concat(order.Take(slot).Reverse()))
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
        if (exit is not { } current || current.Token != token ||
            !current.TryEndAttachment(end.Kind, paneFocused, AwaitingCreatedSelection)) return Finish();
        ClearViewer();
        if (end.Message != null) notice = new NoticeTransition.Show(end.Message, NoticeScope.Workspace);
        Reconcile(Snapshot.FindMachine(current.Machine)!);
        return Finish();
    }

    public WorkspaceTransition ViewerHostingFailed(ViewerToken token, string message)
    {
        if (exit is { } current && current.Token == token && current.TryFailHosting())
        {
            // Failure to mount a cold pane does not cancel a close already sent for it.
            ClearViewer();
            if (!IsClosingTab(current.Tab) && !current.Accepted) exit = null;
            notice = new NoticeTransition.Show(message);
        }
        return Finish();
    }

    void ClearViewer()
    {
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
                Enter(machine.Id, space, live, sibling, focus: current.PaneFocus);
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
        var remaining = Snapshot.FindSpace(current.Space);
        if (remaining?.MachineId != Machine) remaining = null;
        current.ObserveRemoval(machine, remaining);
        // A still-live pane was unplaced, not closed. The disownment edge can last just one revision.
        if (current.Disowned(Snapshot))
        {
            current.Suppress();
            Release(current);
            return;
        }
        if (!current.Exited && !current.Accepted)
        {
            if (remaining == null) Release(current);
            return;
        }
        if (!current.Follow || remaining?.Settling == true)
        {
            Release(current);
            return;
        }
        var focus = current.Accepted || IsClosingTab(current.Tab) ? HandoffFocus.FromClose : current.PaneFocus;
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
        if (current.TryRelease()) viewer = new ViewerTransition.Release();
    }
}
