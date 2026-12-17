using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class WorkspaceSelectionTests
{
    [TestMethod]
    public async Task ReconnectWaitsForSavedPlacementBeforeRestoringTheSelectedSpaceAndRootOnce()
    {
        using var p = new Peer();
        object[] terminals = [Peer.Target("studio/t1"), Peer.Target("studio/t2"), Peer.Owned("studio/t3")];
        var layout = Peer.Layout(Peer.Space("first", "/First", "t1"), Peer.Space("second", "/Second", "t2", "t3"));
        await using var s = await p.OpenSnapshot(terminals, docs: true, remote: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(Peer.Studio), layout); await p.Fence();
        var selection = new WorkspaceSelection(p.Clock);
        var machine = s.Directory.FindMachine(Peer.Studio)!;
        var second = s.Directory.SpacesFor(machine).Last();
        var choice = new TerminalRef(Peer.Studio, "t3");
        selection.Enter(s.Directory, machine, second, choice);
        var lease = await p.Attach(s, _ => { }, choice);

        p.AdvancePoll(); await p.ListMachines(Peer.Machine(state: "connecting"));
        await p.Expect(4, 2); await p.Write(4, 2, []); await p.Fence();
        Assert.IsTrue((await lease.Completion).IsLocalDetach);
        Assert.IsNotNull(selection.Refresh(s.Directory, choice));
        Assert.AreEqual("connecting", selection.Machine?.State);
        Assert.IsNull(selection.Space);
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        await p.ListMachines(Peer.Machine(state: "unreachable")); await p.Fence();
        Assert.IsNull(selection.Refresh(s.Directory));
        Assert.AreEqual("unreachable", selection.Machine?.State);
        Assert.IsNull(selection.Space);

        int read = await Reconnect(p, terminals);
        Assert.IsNull(selection.Refresh(s.Directory));
        Assert.IsNull(selection.Space);
        selection.CancelStartup(); // Opening an overlay is not workspace navigation.
        await p.Reply(read, layout); await p.Fence();
        Assert.AreEqual(choice, selection.Refresh(s.Directory)?.Root);
        Assert.AreEqual("second", selection.Space?.Id);
        Assert.IsNull(selection.Refresh(s.Directory, choice));
    }

    [TestMethod]
    public async Task LateReconnectUsesLiveLabelsAfterThreeSecondsAndFollowsTheRootWhenItsPlacementArrives()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t1"), Peer.Target("studio/t2")], docs: true, remote: true);
        await p.ReplyLayout(); await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout()); await p.Fence();
        var selection = new WorkspaceSelection(p.Clock);
        var machine = s.Directory.FindMachine(Peer.Studio)!;
        selection.Enter(s.Directory, machine, s.Terminals.Single().Space);
        await p.PollRemote(Peer.Studio, "studio", "needs_login");
        selection.Refresh(s.Directory);
        p.AdvancePoll(); await p.ListMachines(Peer.Machine());
        int read = await p.ReadDocument(Peer.Studio); await p.Fence();
        Assert.IsNull(selection.Refresh(s.Directory));
        p.Clock.Advance(TimeSpan.FromMilliseconds(2999));
        Assert.IsNull(selection.Refresh(s.Directory));
        p.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var target = new TerminalRef(Peer.Studio, "t1");
        Assert.AreEqual(target, selection.Refresh(s.Directory)?.Root);
        Assert.AreEqual("work", selection.Space?.Id);
        Assert.IsNull(selection.LayoutTimeout);
        await p.Reply(read, Peer.Layout(Peer.Space("first", "/First", "t2"), Peer.Space("saved", "/Saved", "t1")));
        await p.Fence();
        Assert.IsNull(selection.Refresh(s.Directory, target));
        Assert.AreEqual("saved", selection.Space?.Id);
    }

    [TestMethod]
    public async Task PruningTheLastAbsentRootAfterReconnectFallsBackToTheFirstOccupiedSpace()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("studio/t1"), Peer.Target("studio/t2")],
            docs: true, remote: true, save: true, terminalGet: true);
        var layout = Peer.Layout(Peer.Space("first", "/First", "t1"), Peer.Space("second", "/Second", "t2"));
        await p.ReplyLayout(); await p.Reply(await p.ReadDocument(Peer.Studio), layout); await p.Fence();
        var selection = new WorkspaceSelection(p.Clock);
        var machine = s.Directory.FindMachine(Peer.Studio)!;
        selection.Enter(s.Directory, machine, s.Directory.SpacesFor(machine).Last());
        await p.PollRemote(Peer.Studio, "studio", "unreachable");
        selection.Refresh(s.Directory);
        await p.Reply(await Reconnect(p, Peer.Target("studio/t1")), layout);
        var (probe, args) = await p.Request("terminal.get"); await p.Fence();
        Assert.AreEqual("core-studio/t2", args.GetProperty("terminal").GetString());
        Assert.IsNull(selection.Refresh(s.Directory));
        await p.Refuse(probe, "not_found");
        await p.Reply((await p.Request("doc.set")).Id, new { version = 2 }); await p.Fence();
        Assert.AreEqual(new TerminalRef(Peer.Studio, "t1"), selection.Refresh(s.Directory)?.Root);
        Assert.AreEqual("first", selection.Space?.Id);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task NavigationSupersedesRecoveryAndRemovalDoesNotReselectAnAddedMachine(bool coalesce)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("studio/t1"), Peer.Owned("studio/t2")],
            docs: false, remote: true);
        var local = s.Directory.Machines.Single(m => m.IsLocal);
        var remote = s.Directory.FindMachine(Peer.Studio)!;
        var selection = new WorkspaceSelection(p.Clock);
        var work = s.Directory.SpacesFor(remote).Single();
        var choice = new TerminalRef(Peer.Studio, "t2");
        selection.Enter(s.Directory, remote, work, choice);
        await p.PollRemote(Peer.Studio, "studio", "needs_login");
        selection.Refresh(s.Directory);
        var localEntry = selection.Enter(s.Directory, local, s.Directory.SpacesFor(local).Single());
        await p.PollRemote(Peer.Studio, "studio");
        Assert.IsNull(selection.Refresh(s.Directory, localEntry.Root));
        Assert.AreEqual(local.Id, selection.Machine?.Id);
        Assert.AreEqual(choice, selection.Enter(s.Directory, remote, work).Root);

        p.AdvancePoll(); await p.ListMachines(); await p.Fence();
        if (!coalesce)
        {
            Assert.IsNotNull(selection.Refresh(s.Directory, choice));
            Assert.IsNull(selection.Machine);
            Assert.IsNull(selection.Space);
        }
        await p.Missed(81, Peer.Owned(), Peer.Owned("studio/t1"), Peer.Owned("studio/t2"));
        await p.ListMachines(Peer.Machine()); await p.Fence();
        var entry = selection.Refresh(s.Directory);
        Assert.AreEqual(coalesce, entry != null);
        Assert.IsNull(entry?.Root);
        Assert.IsNull(selection.Machine);
        Assert.IsNull(selection.Space);
        Assert.AreEqual(new TerminalRef(Peer.Studio, "t1"), selection.Enter(s.Directory, remote, work).Root);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task ExactStartupWaitsForItsOwnLayoutAndBrowseDoesNotAttach(bool browse)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t1"), Peer.Owned("studio/t2")], docs: true, remote: true);
        await p.ReadDocument(); // Unrelated Local layout never completes.
        int read = await p.ReadDocument(Peer.Studio);
        var selection = new WorkspaceSelection(p.Clock);
        selection.Start(s.Directory, null, "studio/t2", browse);
        Assert.IsNull(selection.Refresh(s.Directory));
        p.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.IsNull(selection.Refresh(s.Directory));
        await p.Reply(read, Peer.Layout(Peer.Space("saved", "/Saved", "t1", "t2"))); await p.Fence();
        var entry = selection.Refresh(s.Directory);
        Assert.IsNotNull(entry);
        Assert.AreEqual(browse ? null : new TerminalRef(Peer.Studio, "t2"), entry.Root);
        Assert.AreEqual("saved", selection.Space?.Id);
        await p.PollRemote(Peer.Studio, "studio", "unreachable");
        selection.Refresh(s.Directory);
        selection.Start(s.Directory, "studio", null, browse);
        selection.Refresh(s.Directory);
        p.AdvancePoll(); await p.ListMachines(Peer.Machine());
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout()); await p.Fence();
        Assert.IsNull(selection.Refresh(s.Directory));
        Assert.IsNull(selection.Space);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task LateLayoutRestoresTheSavedRootOnlyIfNoLiveFallbackWasShown(bool sibling)
    {
        using var p = new Peer();
        object[] terminals = sibling ? [Peer.Target("studio/t1"), Peer.Owned("studio/t2")] : [Peer.Target("studio/t1")];
        await using var s = await p.OpenSnapshot(terminals, docs: true, remote: true);
        var layout = Peer.Layout(Peer.Space("work", "/Work", "t1"));
        await p.ReplyLayout(); await p.Reply(await p.ReadDocument(Peer.Studio), layout); await p.Fence();
        var selection = new WorkspaceSelection(p.Clock);
        selection.Start(s.Directory, "studio", null, false);
        var root = selection.Refresh(s.Directory)!.Root;
        Assert.IsNotNull(root);
        await p.PollRemote(Peer.Studio, "studio", "unreachable");
        selection.Refresh(s.Directory, root);
        p.AdvancePoll(); await p.ListMachines(Peer.Machine());
        int read = await p.ReadDocument(Peer.Studio); await p.Fence();
        Assert.IsNull(selection.Refresh(s.Directory));
        p.Clock.Advance(TimeSpan.FromSeconds(3));
        var interim = selection.Refresh(s.Directory)?.Root;
        Assert.AreEqual(sibling ? new TerminalRef(Peer.Studio, "t2") : null, interim);
        await p.Reply(read, layout); await p.Fence();
        var entry = selection.Refresh(s.Directory, interim);
        if (sibling)
        {
            Assert.IsNull(entry); // Don't redirect typing to the saved Root after the timeout.
            Assert.AreEqual(interim, selection.Enter(s.Directory, selection.Machine, selection.Space).Root);
        }
        else Assert.AreEqual(root, entry?.Root);
    }

    [TestMethod]
    public async Task ReconnectWhileBrowsingReentersTheSpaceWithoutSelectingARoot()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t1")], docs: false, remote: true);
        var selection = new WorkspaceSelection(p.Clock);
        selection.Start(s.Directory, "studio", null, browse: true);
        selection.Refresh(s.Directory);
        await p.PollRemote(Peer.Studio, "studio", "needs_login");
        selection.Refresh(s.Directory);
        Assert.IsNull(selection.Space);
        await p.PollRemote(Peer.Studio, "studio");
        var entry = selection.Refresh(s.Directory);
        Assert.IsNotNull(entry);
        Assert.IsNull(entry.Root);
        Assert.IsNull(entry.Notice);
        Assert.AreEqual("work", selection.Space?.Id);
        Assert.IsNull(selection.Refresh(s.Directory));
    }

    [TestMethod]
    public async Task ACoalescedDropAndReconnectStillReplacesTheDeadAttachment()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t1")], docs: false, remote: true);
        var selection = new WorkspaceSelection(p.Clock);
        selection.Start(s.Directory, "studio", null, false);
        var root = selection.Refresh(s.Directory)!.Root!;
        var lease = await p.Attach(s, _ => { }, root);
        p.AdvancePoll(); await p.ListMachines(Peer.Machine(state: "unreachable"));
        await p.Expect(4, 2); await p.Write(4, 2, []); await p.Fence();
        Assert.IsTrue((await lease.Completion).IsLocalDetach);
        await p.Missed(81, Peer.Owned("studio/t1")); await p.ListMachines(Peer.Machine()); await p.Fence();
        // CatalogRefreshQueue can deliver only the final connected snapshot to the window.
        Assert.AreEqual(root, selection.Refresh(s.Directory, root)?.Root);
        Assert.IsNull(selection.Refresh(s.Directory, root));
    }

    static async Task<int> Reconnect(Peer p, params object[] terminals)
    {
        int missed = await p.WriteMissed(81, terminals);
        await p.ReplyLayout(); await p.Credit(9, missed); await p.ListMachines(Peer.Machine());
        int read = await p.ReadDocument(Peer.Studio); await p.Fence();
        return read;
    }

    [TestMethod]
    public async Task AnEmptyPendingPruneIsNotALiveTimeoutFallback()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target("studio/t1")], docs: true, remote: true,
            save: true, terminalGet: true);
        var layout = Peer.Layout(Peer.Space("saved", "/Saved", "t1"));
        await p.ReplyLayout(); await p.Reply(await p.ReadDocument(Peer.Studio), layout); await p.Fence();
        var selection = new WorkspaceSelection(p.Clock);
        selection.Start(s.Directory, "studio", null, false);
        var root = selection.Refresh(s.Directory)!.Root;
        await p.PollRemote(Peer.Studio, "studio", "unreachable");
        selection.Refresh(s.Directory, root);
        await p.Reply(await Reconnect(p), layout);
        await p.Call("terminal.get"); await p.Fence();
        Assert.IsNull(selection.Refresh(s.Directory));
        p.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.IsNull(selection.Refresh(s.Directory));
        Assert.IsNull(selection.Space);
        await p.TerminalEvent(82, "studio/t1", "created", Peer.Target("studio/t1")); await p.Fence();
        Assert.AreEqual(new TerminalRef(Peer.Studio, "t1"), selection.Refresh(s.Directory)?.Root);
    }

    static readonly Machine Local = new("core-a", "host", "connected", true);
    static readonly Machine Remote = new("core-b", "studio", "connected", false);
    static readonly TerminalSpace Work = new("sp1", "Work");
    static MachineDirectory DirectoryFor(Machine machine, TerminalSpace space, params string[] ids) =>
        new([machine], ids.Select(id => new LiveTerminal(machine, id, null, space)).ToArray());

    static TerminalRef? Enter(WorkspaceSelection selection, Machine machine, TerminalSpace space, params string[] ids) =>
        selection.Enter(DirectoryFor(machine, space, ids), machine, space).Root;

    [TestMethod]
    public void RestoreTheLastChoiceOrTheFirstLiveTabInStripOrder()
    {
        var memory = new WorkspaceSelection(TimeProvider.System);
        TerminalRef? Visit(params string[] ids) => Enter(memory, Local, Work, ids);
        var first = new TerminalRef(Local.Id, "t3");
        Assert.AreEqual(first, Visit("t3", "t2"));
        Assert.AreEqual(first, Visit("t1", "t2", "t3"));
        var choice = new TerminalRef(Local.Id, "t2");
        memory.Enter(DirectoryFor(Local, Work, "t1", "t2"), Local, Work, choice);
        Assert.AreEqual(choice, Enter(memory, Local, Work with { DisplayName = "Renamed" }, "t1", "t2"));
        Assert.AreEqual(new TerminalRef(Local.Id, "t1"), Visit("t1", "t3"));
        Assert.IsNull(Visit());
        Assert.AreEqual(first, Visit("t3", "t1"));
    }

    [TestMethod]
    public void ChoicesBelongToTheWindowCoreAndSpaceNotTheAliasOrCaption()
    {
        var memory = new WorkspaceSelection(TimeProvider.System);
        var choice = new TerminalRef(Remote.Id, "t2");
        memory.Enter(DirectoryFor(Remote, Work, "t1", "t2"), Remote, Work, choice);
        var other = new TerminalSpace("sp2", "Work");
        var local = new TerminalRef(Local.Id, "t3");
        memory.Enter(DirectoryFor(Local, other, "t1", "t3"), Local, other, local);
        Assert.AreEqual(new TerminalRef(Local.Id, "t1"), Enter(memory, Local, Work, "t1", "t2", "t3"));
        Assert.AreEqual(local, Enter(memory, Local, other, "t1", "t3"));
        Assert.AreEqual(new TerminalRef(Remote.Id, "t1"), Enter(memory, Remote, other, "t1", "t2"));
        var renamed = Remote with { Name = "lab" };
        Assert.AreEqual(choice, Enter(memory, renamed, Work, "t1", "t2"));
        var replacement = Remote with { Id = "replacement" };
        Assert.AreEqual(new TerminalRef(replacement.Id, "t1"), Enter(memory, replacement, Work, "t1", "t2"));
        Assert.AreEqual(new TerminalRef(Remote.Id, "t1"), Enter(new WorkspaceSelection(TimeProvider.System), Remote, Work, "t1", "t2"));
    }
}
