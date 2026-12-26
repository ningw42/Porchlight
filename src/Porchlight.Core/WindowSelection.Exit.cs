using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class WindowSelection
{
    // The strip loses its selection on the first signal. Keep the outgoing tab's
    // identity and slot until the second signal, even after releasing its terminal view.
    sealed class TabExitTracker(TabSnapshot tab, SpaceSnapshot space, MachineSnapshot machine,
        TerminalSessionSnapshot pane, TerminalViewToken token, long revision)
    {
        public readonly TabId Tab = tab.Id;
        public readonly MachineId Machine = machine.Id, Executor = pane.ExecutionMachineId;
        public readonly TerminalSessionId Pane = pane.Id;
        public readonly TerminalViewToken Token = token;
        public SpaceId Space { get; private set; } = space.Id;
        public int Slot { get; private set; } = space.Tabs.IndexOf(tab);
        public LayoutNode? BeforePaneLoss { get; private set; }
        LayoutNode layout = tab.Layout;
        SpaceId[] order = [.. machine.Spaces.Select(s => s.Id)];
        bool removed, observedEmpty;

        enum TerminalViewState { Active, Retiring, Ended, Exited, StreamLost }
        TerminalViewState terminalView;
        public bool Active => terminalView == TerminalViewState.Active;
        public bool StreamLost => terminalView == TerminalViewState.StreamLost;
        public bool Exited => terminalView == TerminalViewState.Exited;
        public HandoffFocus PaneFocus { get; private set; } = HandoffFocus.FromPane;
        public bool Accepted { get; private set; }
        public bool Pending => Accepted || Exited || removed;
        public bool Follow { get; private set; } = true;
        public void Suppress() => Follow = false;

        public bool TryRelease()
        {
            if (!Active) return false;
            terminalView = TerminalViewState.Retiring;
            return true;
        }

        public bool TryFailHosting()
        {
            if (!Active) return false;
            terminalView = TerminalViewState.Ended;
            return true;
        }

        public bool TryEndAttachment(AttachmentEndKind kind, bool focused, bool creating)
        {
            if (!Active && terminalView != TerminalViewState.Retiring) return false;
            terminalView = kind switch {
                AttachmentEndKind.Detached => TerminalViewState.Ended,
                AttachmentEndKind.Exited => TerminalViewState.Exited,
                _ => TerminalViewState.StreamLost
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

        public bool NeedsRenewal(MultiplexerSnapshot snapshot) =>
            NeedsRenewal(snapshot.FindMachine(Machine)) || NeedsRenewal(snapshot.FindMachine(Executor));

        public bool NeedsRenewal(MachineSnapshot? route) =>
            route?.DroppedRevision > revision || route?.AddedRevision > revision;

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

    public WindowTransition AttachmentEnded(TerminalViewToken token, AttachmentEnd end, bool paneFocused)
    {
        if (exit?.Token != token) return Finish();
        // In particular, a close already accepted before a stream failure still counts.
        Fold();
        if (exit is not { } current || current.Token != token ||
            !current.TryEndAttachment(end.Kind, paneFocused, AwaitingCreatedSelection)) return Finish();
        ClearTerminalView();
        if (end.Message != null) ShowNotice(end.Message, NoticeScope.Pane);
        Reconcile(Snapshot.FindMachine(current.Machine)!);
        return Finish();
    }

    public WindowTransition TerminalViewHostingFailed(TerminalViewToken token, string message)
    {
        if (exit is { } current && current.Token == token && current.TryFailHosting())
        {
            // Failure to mount a cold pane does not cancel a close already sent for it.
            ClearTerminalView();
            if (!IsClosingTab(current.Tab) && !current.Accepted) exit = null;
            ShowNotice(message);
        }
        return Finish();
    }

    void ClearTerminalView()
    {
        Tab = null;
        Focus = null;
        terminalView = new TerminalViewTransition.Clear();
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
        // A live terminal session lost its placement without exiting. The disownment edge can last just one revision.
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
        if (current.TryRelease()) terminalView = new TerminalViewTransition.Release();
    }
}
