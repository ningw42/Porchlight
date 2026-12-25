using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.Tests;

[TestClass]
public class SnapshotTests
{
    static readonly MachineId Owner = new("z"), Remote = new("a");
    static readonly SpaceId Desk = new("notes");
    static readonly TabId Page = new("review");
    static readonly TerminalSessionSnapshot Shell = new(new("oak"), Owner, "Console"),
        Editor = new(new("birch"), Remote, "Edit"), Build = new(new("cedar"), Owner, "Compile");

    static MachineSnapshot Machine(MachineId id, params SpaceSnapshot[] spaces) =>
        new(id, "Machine", id == Owner, MachineState.Connected, "online", null, [.. spaces]);
    static SpaceSnapshot Space(params TabSnapshot[] tabs) => new(Desk, Owner, "Desk", [.. tabs]);
    static TabSnapshot Tab(LayoutNode layout) => new(Page, Desk, "Code", "Code review", layout);
    static PaneNode Pane(TerminalSessionSnapshot session) => new(session.Id);

    [TestMethod]
    public void OnlyOfflineMachinesAreEligibleForReconnect()
    {
        var machine = Machine(Remote);
        Assert.IsFalse(machine.IsReconnectEligible);
        Assert.IsFalse((machine with { State = MachineState.Connecting }).IsReconnectEligible);
        Assert.IsTrue((machine with { State = MachineState.NeedsAttention }).IsReconnectEligible);
        Assert.IsTrue((machine with { State = MachineState.Unavailable }).IsReconnectEligible);
    }

    [TestMethod]
    public void RemovingPanesPreservesTheSurvivingTabThenLeavesAnEmptySpace()
    {
        var split = new SplitNode(SplitDirection.Horizontal, 0.25, Pane(Shell),
            new SplitNode(SplitDirection.Vertical, 0.6, Pane(Editor), Pane(Build)));
        var tab = Tab(split);
        var space = Space(tab);
        var owner = Machine(Owner, space);
        var snapshot = MultiplexerSnapshot.Connecting(6).Next(new(true, false, false),
            [owner, Machine(Remote)], [Build, Shell, Editor], [], []);
        var placement = snapshot.FindPlacement(Editor.Id)!;
        var stampedOwner = snapshot.FindMachine(Owner)!;
        Assert.AreSame(stampedOwner, placement.Machine);
        Assert.AreSame(space, snapshot.FindSpace(Desk));
        Assert.AreSame(tab, snapshot.FindTab(Page));
        Assert.AreSame(Editor, snapshot.FindSession(Editor.Id));
        Assert.AreSame(Editor, snapshot.Sessions[Editor.Id]);
        Assert.AreEqual(new PanePlacement(stampedOwner, space, tab, Editor), placement);
        Assert.AreEqual(Remote, placement.Session.ExecutionMachineId);
        Assert.IsNull(snapshot.FindBackstage(Editor.Id));
        Assert.AreSame(split, placement.Tab.Layout);

        var collapsed = snapshot.Next(default,
            [Machine(Owner, Space(Tab(new SplitNode(SplitDirection.Horizontal, 0.25, Pane(Shell), Pane(Editor))))), Machine(Remote)],
            [Shell, Editor], [], []);
        Assert.AreEqual(Page, collapsed.FindPlacement(Editor.Id)!.Tab.Id);
        Assert.IsNull(collapsed.FindPlacement(Build.Id));
        Assert.IsNull(collapsed.FindSession(Build.Id));
        Assert.AreSame(Build, snapshot.FindPlacement(Build.Id)!.Session);

        var last = collapsed.Next(default, [Machine(Owner, Space(Tab(Pane(Shell))))], [Shell], [], []);
        Assert.AreEqual(Page, last.FindPlacement(Shell.Id)!.Tab.Id);
        var empty = last.Next(default, [Machine(Owner, Space())], [], [], []);
        Assert.IsEmpty(empty.FindSpace(Desk)!.Tabs);
        Assert.IsNull(empty.FindTab(Page));
        Assert.IsNull(empty.FindMachine(Remote));
        Assert.IsFalse(empty.Capabilities.CanCreateSpace || empty.Capabilities.CanCreateTab || empty.Capabilities.CanCloseTab);
    }

    [TestMethod]
    public void OnlySessionsMayOmitTheProgram()
    {
        Assert.IsNull(Shell.Program);
        var program = new ProgramIdentity("Editor", "edit");
        var session = Shell with { Program = program };
        var agent = new AgentSnapshot(session.Id, program, AgentStatus.Working);
        Assert.AreEqual(program, session.Program);
        Assert.AreEqual(program, agent.Program);
    }

    [TestMethod]
    public void RequiredReferencesRejectNullOnConstructionAndCopyButAllowEmptyText()
    {
        var layout = Pane(Shell);
        var tab = new TabSnapshot(Page, Desk, "", "", layout);
        var space = new SpaceSnapshot(Desk, Owner, "", [tab]);
        var machine = new MachineSnapshot(Owner, "", true, MachineState.Connected, "", null, [space]);
        var session = Shell with { Title = "" };
        var agent = new AgentSnapshot(Shell.Id, new(""), AgentStatus.Idle);
        var placement = new PanePlacement(machine, space, tab, session);

        Reject(() => new MachineSnapshot(Owner, null!, true, MachineState.Connected, "", null, []),
            () => machine with { DisplayName = null! });
        Reject(() => new MachineSnapshot(Owner, "", true, MachineState.Connected, null!, null, []),
            () => machine with { StatusLabel = null! });
        Reject(() => new SpaceSnapshot(Desk, Owner, null!, []), () => space with { DisplayName = null! });
        Reject(() => new TabSnapshot(Page, Desk, null!, "", layout), () => tab with { Title = null! });
        Reject(() => new TabSnapshot(Page, Desk, "", null!, layout), () => tab with { AccessibleLabel = null! });
        Reject(() => Tab(null!), () => tab with { Layout = null! });
        Reject(() => new TerminalSessionSnapshot(Shell.Id, Owner, null!), () => session with { Title = null! });
        Reject(() => new AgentSnapshot(Shell.Id, null!, AgentStatus.Idle), () => agent with { Program = null! });
        Reject(() => new PanePlacement(null!, space, tab, session), () => placement with { Machine = null! });
        Reject(() => new PanePlacement(machine, null!, tab, session), () => placement with { Space = null! });
        Reject(() => new PanePlacement(machine, space, null!, session), () => placement with { Tab = null! });
        Reject(() => new PanePlacement(machine, space, tab, null!), () => placement with { Session = null! });

        static void Reject(Func<object> construct, Func<object> copy)
        {
            Assert.Throws<ArgumentNullException>(construct);
            Assert.Throws<ArgumentNullException>(copy);
        }
    }

    [TestMethod]
    public void HierarchyRequiresGlobalKeysAndMatchingOwners()
    {
        var tab = Tab(Pane(Shell));
        var space = Space(tab);
        var other = new SpaceId("other");
        Invalid([Machine(Owner), Machine(Owner)]);
        Invalid([Machine(Owner, Space()), Machine(Remote, Space() with { MachineId = Remote })]);
        Invalid([Machine(Owner, space), Machine(Remote,
            new SpaceSnapshot(other, Remote, "Other", [tab with { SpaceId = other, Layout = Pane(Editor) }]))], Shell, Editor);
        Invalid([Machine(Owner, Space() with { MachineId = Remote }), Machine(Remote)]);
        Invalid([Machine(Owner, Space(tab with { SpaceId = other }), Space() with { Id = other })], Shell);
        foreach (var state in new[] { MachineState.Connecting, MachineState.NeedsAttention, MachineState.Unavailable })
            Invalid([Machine(Owner, Space()) with { State = state }]);

        // default(struct) bypasses the ID constructor.
        Invalid([Machine(default)]);
        Invalid([Machine(Owner, Space() with { Id = default })]);
        Invalid([Machine(Owner, Space(tab with { Id = default }))], Shell);

        static void Invalid(MachineSnapshot[] machines, params TerminalSessionSnapshot[] sessions) =>
            Assert.Throws<ArgumentException>(() => MultiplexerSnapshot.Connecting(0).Next(default, machines, sessions, [], []));
    }

    [TestMethod]
    public void SessionsExactlyPartitionIntoPanesAndBackstageOnAvailableMachines()
    {
        var tab = Tab(Pane(Shell));
        var entry = new BackstageEntry(Build.Id, Owner);
        Invalid([tab], [Shell, Shell], []);
        Invalid([tab], [], []);
        Invalid([], [], [entry]);
        Invalid([tab], [Shell, Build], []);
        Invalid([tab, tab with { Id = new("another") }], [Shell], []);
        Invalid([Tab(new SplitNode(SplitDirection.Vertical, 0.5, Pane(Shell), Pane(Shell)))], [Shell], []);
        Invalid([], [Build], [entry, entry]);
        Invalid([], [Build with { Id = default }], [entry with { SessionId = default }]);
        Invalid([tab], [Shell], [new(Shell.Id, Owner)]);
        Invalid([tab], [Shell with { ExecutionMachineId = new("absent") }], []);
        Invalid([tab], [Shell with { ExecutionMachineId = Remote }], []);
        Invalid([], [Editor], [new(Editor.Id, Owner)]);

        static void Invalid(TabSnapshot[] tabs, TerminalSessionSnapshot[] sessions, BackstageEntry[] backstage) =>
            Assert.Throws<ArgumentException>(() => MultiplexerSnapshot.Connecting(0).Next(default,
                [Machine(Owner, Space(tabs)), Machine(Remote) with { State = MachineState.Unavailable }], sessions, backstage, []));
    }

    [TestMethod]
    public void BackstageLineageUsesTheSurvivingOriginAndCannotCycleOrCrossContainers()
    {
        var parent = new BackstageEntry(Editor.Id, Owner, Desk, Shell.Id);
        var child = new BackstageEntry(Build.Id, Owner, Desk, Shell.Id, Editor.Id);
        var snapshot = Snapshot(child, parent);
        Assert.AreSame(child, snapshot.Backstage[0]); // Parent need not precede child.
        Assert.AreSame(parent, snapshot.FindBackstage(child.ParentSessionId!.Value));
        Assert.AreEqual(Remote, snapshot.Sessions[parent.SessionId].ExecutionMachineId);
        Assert.IsNull(snapshot.FindPlacement(parent.SessionId));
        var flat = Snapshot(new(Build.Id, Owner), new(Editor.Id, Owner, Desk));
        Assert.IsNull(flat.Backstage[0].OriginSpaceId);
        Assert.IsNull(flat.Backstage[1].OriginPaneSessionId);

        Invalid(new(Build.Id, new("offline")), parent);
        Invalid(new(Build.Id, new("missing")), parent);
        Invalid(new(Build.Id, Remote, Desk), parent);
        Invalid(new(Build.Id, Owner, new("missing")), parent);
        Invalid(child with { OriginPaneSessionId = Editor.Id }, parent);
        Invalid(child with { OriginPaneSessionId = null }, parent);
        Invalid(child, parent with { OriginPaneSessionId = null });
        Invalid(child with { OriginPaneSessionId = new("other-pane") }, parent);
        Invalid(new(Build.Id, Owner, null, Shell.Id), parent);
        Invalid(new(Build.Id, Owner, new("other"), Shell.Id), parent);
        Invalid(child with { ParentSessionId = Shell.Id }, parent);
        Invalid(child with { ParentSessionId = Build.Id }, parent);
        Invalid(child, parent with { ParentSessionId = Build.Id });
        Invalid(child, new(Editor.Id, Owner, new("other")));
        Invalid(new(Build.Id, Owner, ParentSessionId: Editor.Id), new(Editor.Id, Remote));

        static MultiplexerSnapshot Snapshot(BackstageEntry first, BackstageEntry second)
        {
            var other = new TerminalSessionSnapshot(new("other-pane"), Owner, "");
            var layout = new SplitNode(SplitDirection.Horizontal, 0.5, Pane(Shell), Pane(other));
            return MultiplexerSnapshot.Connecting(1).Next(default,
                [Machine(Owner, Space(Tab(layout)), Space() with { Id = new("other") }), Machine(Remote),
                 Machine(new("offline")) with { State = MachineState.Connecting }],
                [Shell, other, Editor, Build], [first, second], []);
        }
        static void Invalid(BackstageEntry first, BackstageEntry second) =>
            Assert.Throws<ArgumentException>(() => Snapshot(first, second));
    }

    [TestMethod]
    public void OnlyPlacedSessionsCanHaveOneAgentAndOnlyInputRequestsCanSpecifyAKind()
    {
        var prompt = new AgentSnapshot(Shell.Id, new("Edit"), AgentStatus.NeedsInput, InputRequest.Auth);
        Assert.AreEqual(AttentionKind.NeedsInput, Snapshot(prompt).Agents.Single().AttentionKind);
        Assert.IsTrue(Snapshot(prompt with { RequestedInput = null }).Agents.Single().NeedsAttention);
        foreach (var status in new[] { AgentStatus.Working, AgentStatus.Idle, AgentStatus.Done })
        {
            var agent = new AgentSnapshot(Shell.Id, new("Edit"), status);
            var row = Snapshot(agent).Agents.Single();
            Assert.AreEqual<AttentionKind?>(status == AgentStatus.Done ? AttentionKind.Done : null, row.AttentionKind);
            Assert.AreEqual(status == AgentStatus.Done, row.NeedsAttention);
            Assert.Throws<ArgumentException>(() => Snapshot(prompt with { Status = status }));
        }
        Assert.Throws<ArgumentException>(() => Snapshot(prompt, prompt));
        Assert.Throws<ArgumentException>(() => Snapshot(prompt with { SessionId = Build.Id }));
        Assert.Throws<ArgumentException>(() => Snapshot(prompt with { SessionId = Editor.Id }));

        static MultiplexerSnapshot Snapshot(params AgentSnapshot[] agents) =>
            MultiplexerSnapshot.Connecting(1).Next(default,
                [Machine(Owner, Space(Tab(Pane(Shell))))], [Shell, Build], [new(Build.Id, Owner)], agents);
    }

    [TestMethod]
    public void SnapshotRetainsServerOrderAndOwnsItsCollectionsUntilDisconnected()
    {
        var tabs = Space(Tab(Pane(Shell)), Tab(Pane(Build)) with { Id = new("first") });
        var owner = Machine(Owner, tabs, Space() with { Id = new("archive") });
        MachineSnapshot[] machines = [owner, Machine(Remote)];
        TerminalSessionSnapshot[] sessions = [Editor, Shell, Build];
        BackstageEntry[] backstage = [new(Editor.Id, Owner)];
        AgentSnapshot[] agents = [new(Shell.Id, new("Edit"), AgentStatus.Idle), new(Build.Id, new("Make"), AgentStatus.Done)];
        var live = MultiplexerSnapshot.Connecting(13).Next(new(false, true, false), machines, sessions, backstage, agents, "Read only");
        Array.Clear(machines);
        Array.Clear(sessions);
        Array.Clear(backstage);
        Array.Clear(agents);
        Assert.AreEqual(14L, live.Revision);
        Assert.AreEqual("Read only", live.DiagnosticWarning);
        Assert.AreEqual(new MultiplexerCapabilities(false, true, false), live.Capabilities);
        CollectionAssert.AreEqual(new[] { Owner, Remote }, live.Machines.Select(m => m.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "notes", "archive" }, live.Machines[0].Spaces.Select(s => s.Id.Value).ToArray());
        CollectionAssert.AreEqual(new[] { "review", "first" }, live.FindSpace(Desk)!.Tabs.Select(t => t.Id.Value).ToArray());
        Assert.AreSame(Editor, live.Sessions[live.Backstage.Single().SessionId]);
        Assert.AreEqual(Shell.Id, live.Agents[0].SessionId);
        Assert.AreEqual(ConnectionState.Connected, live.Connection);
        Assert.IsNull(live.Status);
        var disconnected = MultiplexerSnapshot.Ended("Lost connection");
        Assert.AreEqual(ConnectionState.Ended, disconnected.Connection);
        Assert.AreEqual("Lost connection", disconnected.Status);
        Assert.AreEqual(long.MaxValue, disconnected.Revision);
        Assert.IsTrue(disconnected.Revision > live.Revision);
        Assert.IsEmpty(disconnected.Machines);
        Assert.IsEmpty(disconnected.Sessions);
        Assert.IsEmpty(disconnected.Agents);
        Assert.IsEmpty(disconnected.Backstage);
        Assert.AreEqual(default, disconnected.Capabilities);
        Assert.IsNull(disconnected.DiagnosticWarning);
    }

    [TestMethod]
    public void DisownmentDescribesOnlyThisTransitionAndNeverACatalogSession()
    {
        var startup = MultiplexerSnapshot.Connecting(1);
        Assert.IsEmpty(startup.DisownedSessions);
        Assert.IsEmpty(MultiplexerSnapshot.Ended("Done").DisownedSessions);
        TerminalSessionId[] lost = [Build.Id, Editor.Id];
        var update = startup.Next(default, [], [], [], [], disownedSessions: lost);
        Array.Clear(lost);
        CollectionAssert.AreEqual(new[] { Build.Id, Editor.Id }, update.DisownedSessions.ToArray());
        Assert.IsTrue(update.IsDisowned(Editor.Id));
        Assert.IsFalse(update.IsDisowned(Shell.Id));
        var later = update.Next(default, [], [], [], []);
        Assert.IsEmpty(later.DisownedSessions);
        Assert.IsFalse(later.IsDisowned(Editor.Id));

        Invalid(default(TerminalSessionId));
        Invalid(Editor.Id, Editor.Id);
        Invalid(Shell.Id);
        Invalid(Build.Id);

        static void Invalid(params TerminalSessionId[] ids) =>
            Assert.Throws<ArgumentException>(() => MultiplexerSnapshot.Connecting(0).Next(default,
                [Machine(Owner, Space(Tab(Pane(Shell))))], [Shell, Build], [new(Build.Id, Owner)], [], disownedSessions: ids));
    }

    [TestMethod]
    public void NextRemembersDropsAndReplacementsAcrossCoalescedReads()
    {
        var remote = Machine(Remote);
        var waiting = remote with { State = MachineState.Connecting };
        var initial = MultiplexerSnapshot.Connecting(1).Next(default, [waiting, Machine(Owner)], [], [], []);
        Assert.AreEqual(ConnectionState.Connected, initial.Connection);
        Assert.AreEqual(2L, initial.Revision);
        Check(initial, 2, 0);
        var connected = initial.Next(default, [remote], [], [], []);
        Check(connected, 2, 0);
        var renamed = connected.Next(default, [remote with { DisplayName = "Moved" }], [], [], []);
        Check(renamed, 2, 0);
        var down = renamed.Next(default, [waiting], [], [], []);
        Check(down, 2, 5);
        var offline = down.Next(default, [remote with { State = MachineState.Unavailable }], [], [], []);
        var recovered = offline.Next(default, [remote], [], [], []);
        Check(recovered, 2, 5);
        var removed = recovered.Next(default, [], [], [], []);
        Check(removed.Next(default, [recovered.Machines.Single()], [], [], []), 9, 0);
        Check(connected, 2, 0);

        Assert.Throws<InvalidOperationException>(() => MultiplexerSnapshot.Ended("Done").Next(default, [], [], [], []));
        Assert.Throws<InvalidOperationException>(() =>
            MultiplexerSnapshot.Connecting(long.MaxValue - 1).Next(default, [], [], [], []));

        static void Check(MultiplexerSnapshot snapshot, long added, long dropped)
        {
            var machine = snapshot.FindMachine(Remote)!;
            Assert.AreEqual(added, machine.AddedRevision);
            Assert.AreEqual(dropped, machine.DroppedRevision);
        }
    }

    [TestMethod]
    public void OnlyConnectedMachinesAndEmptySpacesCanBeSettling()
    {
        var space = Space();
        var machine = Machine(Owner, space);
        Assert.IsFalse(space.Settling);
        Assert.IsFalse(machine.Settling);
        var pending = Machine(Owner, space with { Settling = true }) with { Settling = true };
        var snapshot = MultiplexerSnapshot.Connecting(0).Next(default, [pending], [], [], []);
        Assert.IsTrue(snapshot.FindMachine(Owner)!.Settling);
        Assert.IsTrue(snapshot.FindSpace(Desk)!.Settling);
        Assert.Throws<ArgumentException>(() => snapshot.Next(default,
            [Machine(Owner) with { State = MachineState.Connecting, Settling = true }], [], [], []));
        Assert.Throws<ArgumentException>(() => snapshot.Next(default,
            [Machine(Owner, Space(Tab(Pane(Shell))) with { Settling = true })], [Shell], [], []));
    }

    [TestMethod]
    public void LaunchDescribesTheRequestEvenWhenItsTargetIsAbsent()
    {
        var startup = MultiplexerSnapshot.Connecting(1);
        Assert.IsNull(startup.Launch);
        Assert.IsNull(MultiplexerSnapshot.Ended("Failed").Launch);
        var live = startup.Next(default, [Machine(Owner)], [], [], []);
        Assert.IsNull(live.Launch);
        var exact = new LaunchTarget(Owner, Shell.Id, Exact: true, Settling: true);
        Assert.AreEqual(exact, WithLaunch(exact).Launch);
        Assert.AreEqual(Shell.Id, WithLaunch(exact with { Settling = false }).Launch!.Session);
        Assert.AreEqual(Owner, WithLaunch(new(Owner)).Launch!.Machine);
        Assert.IsNull(WithLaunch(new(null, Exact: true)).Launch!.Machine);
        Assert.Throws<ArgumentException>(() => WithLaunch(new(null, Shell.Id, Exact: true)));
        Assert.Throws<ArgumentException>(() => WithLaunch(new(Owner, Shell.Id)));
        Assert.Throws<ArgumentException>(() => WithLaunch(new(null, Settling: true)));

        MultiplexerSnapshot WithLaunch(LaunchTarget target) => live.Next(default, [], [], [], [], launch: target);
    }

    [TestMethod]
    public void StartupProgressAndFailureHaveNoLiveCatalog()
    {
        Assert.IsNull(MultiplexerSnapshot.Connecting(1).Status);
        var progress = MultiplexerSnapshot.Connecting(2, "Starting");
        Assert.AreEqual(ConnectionState.Connecting, progress.Connection);
        Assert.AreEqual(2L, progress.Revision);
        Assert.AreEqual("Starting", progress.Status);
        Assert.IsEmpty(progress.Machines);
        Assert.IsEmpty(progress.Sessions);
        Assert.IsEmpty(progress.Backstage);
        Assert.IsEmpty(progress.Agents);
        Assert.AreEqual(default, progress.Capabilities);
        Assert.IsNull(progress.DiagnosticWarning);
        Assert.Throws<ArgumentException>(() => MultiplexerSnapshot.Ended(""));
        Assert.Throws<ArgumentException>(() => MultiplexerSnapshot.Ended(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => MultiplexerSnapshot.Connecting(long.MaxValue));
    }

    [TestMethod]
    public void LiveRevisionsAndAdditionStampsStartAboveZero()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MultiplexerSnapshot.Connecting(-1));
        var first = MultiplexerSnapshot.Connecting(0).Next(default, [Machine(Owner)], [], [], []);
        Assert.AreEqual(1L, first.Revision);
        Assert.AreEqual(1L, first.Machines.Single().AddedRevision);
        Assert.IsEmpty(typeof(MultiplexerSnapshot).GetConstructors());
    }
}
