using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class LayoutRpcTests
{
    static object Layout(string folder) => Peer.Layout(Peer.Space("sp1", folder, Peer.Address));

    [TestMethod]
    public async Task RemoteAndLocalTwinReceiveOnlyTheirOwnLayouts()
    {
        using var p = new Peer(); var open = p.Open();
        await p.Hello(machines: true, docs: true); await p.Call("machine.list");
        await p.Reply(4, new { machines = new[] { new { id = Peer.Studio, name = "studio", state = "connected" },
            new { id = "offline", name = "away", state = "unreachable" } } });
        await p.Call("events.subscribe");
        await p.Reply(2, new { channel = 9, seq = 80, terminals = new[] { Peer.Target(), Peer.Target("studio/t74") } });
        await using var s = await open.WaitAsync(TimeSpan.FromSeconds(4));
        int local = await p.ReadDocument(), remote = await p.ReadDocument(Peer.Studio);
        Assert.AreNotEqual(local, remote);
        string Space(string address) => s.Terminals.Single(t => t.Address == address).Space.DisplayName;
        var localMachine = s.Directory.Machines.Single(m => m.IsLocal);
        var studio = s.Directory.Machines.Single(m => m.Name == "studio");
        await p.Reply(remote, Layout("Studio")); await p.Fence();
        Assert.IsFalse(s.Directory.AwaitingLayout(studio)); Assert.IsTrue(s.Directory.AwaitingLayout(localMachine));
        Assert.AreEqual("Studio", Space("studio/t74")); Assert.IsEmpty(s.Directory.SpacesFor(localMachine));
        await p.Reply(local, Layout("Work")); await p.Fence();
        Assert.AreEqual("Studio", Space("studio/t74")); Assert.AreEqual("Work", Space("t74"));

        await p.Credit(9, await p.WriteDocumentEvent(81, new { name = "herdr-app" }, "studio")); await p.Fence();
        int refresh = await p.ChangedDocument(82, remote: true);
        await p.Reply(refresh, Layout("Updated")); await p.Fence();
        Assert.AreEqual("Updated", Space("studio/t74")); Assert.AreEqual("Work", Space("t74"));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task MissingOrRefusedLayoutDoesNotBlockStartup(bool advertised)
    {
        using var p = new Peer(); var open = p.Open();
        await p.Hello(docs: advertised); await p.Call("events.subscribe"); await p.Subscribe();
        await using var s = await open; var machine = s.Directory.Machines.Single();
        if (advertised)
        {
            Assert.IsTrue(s.Directory.AwaitingLayout(machine));
            await p.Refuse(await p.ReadDocument()); await p.Fence();
        }
        Assert.IsFalse(s.Directory.AwaitingLayout(machine));
        Assert.AreEqual("work", s.Directory.StartupSpace(machine, null)?.Id);
    }

    [TestMethod]
    [DataRow("refused", false)]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":false}}""", false)]
    [DataRow("""{"value":{"schema":1,"spaces":[{"id":"sp1","folder":"/Work","terminals":["t74"]}]}}""", true)]
    [DataRow("""{"version":1,"value":{"schema":2,"spaces":[{"id":"sp1","folder":"/Work","terminals":["t74"]}]}}""", false)]
    public async Task ReadOnlyCoreProjectsOnlySupportedLayoutsWithoutSaveWarnings(string result, bool placed)
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Target()], docs: true, save: false);
        int read = await p.ReadDocument();
        if (result == "refused") await p.Refuse(read); else await p.Reply(read, JsonElement.Parse(result));
        await p.Fence();
        Assert.IsNull(s.Directory.LayoutWarning);
        if (placed) Assert.AreEqual("sp1", s.Terminals.Single().Space.Id);
        else Assert.IsEmpty(s.Terminals);
        Assert.IsFalse(s.Directory.AwaitingLayout(s.Directory.Machines.Single()));
    }

    [TestMethod]
    public async Task AWriteAndItsWarningFollowTheMachineAcrossRename()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Peer.Owned("studio/t1")], docs: true, remote: true, save: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(Peer.Studio), Peer.Layout());
        var (write, args) = await p.Request("doc.set"); Peer.CheckDocument(args, Peer.Studio);
        await p.PollRemote(Peer.Studio, "office");
        await p.Refuse(write); await p.Fence();
        StringAssert.StartsWith(s.Directory.LayoutWarning, "office:");
        await p.PollRemote(Peer.Studio, "desk");
        StringAssert.StartsWith(s.Directory.LayoutWarning, "desk:");
        Assert.AreEqual("desk/t1", s.Terminals.Single().Address);
    }

    [TestMethod, DataRow("original"), DataRow("replacement")]
    public async Task RetiredReplyCannotOverwriteReconnectedOrReassignedMachine(string currentId)
    {
        using var p = new Peer(); var open = p.Open();
        Task Listing(string id, string state) => p.Reply(4, new { machines = new[] { new { id, name = "studio", state } } });
        await p.Hello(machines: true, docs: true); await p.Call("machine.list"); await Listing("original", "connected");
        await p.Call("events.subscribe");
        await p.Reply(2, new { channel = 9, seq = 80, terminals = new[] { Peer.Target("studio/t74") } });
        await using var s = await open.WaitAsync(TimeSpan.FromSeconds(4));
        await p.ReadDocument(); // Leave the local request pending throughout both refreshes.
        int retired = await p.ReadDocument("original");
        p.AdvancePoll(); await p.Call("machine.list"); await Listing("original", "unreachable"); await p.Fence();
        Assert.IsEmpty(s.Terminals);
        p.AdvancePoll(); await p.Call("machine.list"); await Listing(currentId, "connected");
        int current = await p.ReadDocument(currentId); Assert.AreNotEqual(retired, current);
        await p.Reply(current, Layout("Current")); await p.Reply(retired, Layout("Stale")); await p.Fence();
        if (currentId != "original")
        {
            Assert.IsEmpty(s.Terminals);
            await p.TerminalEvent(81, "studio/t74", "created", Peer.Target("studio/t74"));
        }
        Assert.AreEqual("Current", s.Terminals.Single().Space.DisplayName);
    }

    [TestMethod]
    public async Task DirtyReadRetriesOnceAfterOptionalErrorWhileAttachIsPending()
    {
        using var p = new Peer(); var open = p.Open();
        await p.Hello(docs: true); await p.Call("events.subscribe"); await p.Subscribe();
        await using var s = await open.WaitAsync(TimeSpan.FromSeconds(4));
        int first = await p.ReadDocument();
        foreach (int seq in new[]{81,82})
        {
            byte[] missed = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "missed", @params = new { seq, terminals = new[] { Peer.Owned() } } }), 10];
            await p.Write(9, 0, missed); await p.Credit(9, missed.Length); // no duplicate request before reply
        }
        var lease = s.Attach(new(s.Identity.Id, Peer.Address), 24, 80, _ => {});
        var (attachId, _) = await p.Request("terminal.attach"); Assert.AreNotEqual(first, attachId);
        await p.Write(0, 0, JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = first, error = new { code = -32601, message = "unsupported" } }));
        int retry = await p.ReadDocument(); Assert.AreNotEqual(first, retry); Assert.AreNotEqual(attachId, retry);
        await p.Attached(attachId); Assert.IsTrue(await lease.Accepted.WaitAsync(TimeSpan.FromSeconds(4)));
        await p.Reply(retry, Layout("Work")); await p.Fence();
        Assert.AreEqual("Work", s.Terminals.Single().Space.DisplayName);
        await p.Detach(lease,4); await p.Fence();
    }
}
