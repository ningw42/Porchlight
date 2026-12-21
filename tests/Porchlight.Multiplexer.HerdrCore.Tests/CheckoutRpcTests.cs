using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class CheckoutRpcTests
{
    const string Alias = "studio", MachineId = Peer.Studio;
    const string Local = Peer.Address, Remote = Alias + "/" + Local;

    static object Foreground(string cwd) => new { pid = 123, name = "sh", argv = new[] { "sh" }, cwd };
    static object Terminal(string address, string cwd, string? foreground = null) => new {
        address, state = "live", cwd, foreground = foreground is null ? null : Foreground(foreground) };
    static object Space(string id, params string[] terminals) => Peer.Space(id, "/saved/layout-folder", terminals);
    static Task Checkout(Peer p, int id, string top, string branch = "main") => p.Reply(id, new { code = 0,
        timed_out = false, truncated = false, stdout = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{top}\n{branch}\n")), stderr = "" });
    static string Name(CoreSession s, string address) => s.Directory.Terminals.Single(t => t.Address == address).Space.DisplayName;

    static Task<CoreSession> Open(Peer p, object[] terminals, bool remote = false, bool exec = true) =>
        p.OpenSnapshot(terminals, docs: true, remote: remote, exec: exec);

    static async Task<int> Probe(Peer p, string cwd, string? on = null)
    {
        var (id, args) = await p.Request("machine.exec");
        CollectionAssert.AreEquivalent(on is null ? new[] { "argv", "timeout" } : new[] { "argv", "timeout", "on" },
            args.EnumerateObject().Select(field => field.Name).ToArray());
        if (on != null) Assert.AreEqual(on, args.GetProperty("on").GetString());
        Assert.AreEqual(30, args.GetProperty("timeout").GetInt32());
        CollectionAssert.AreEqual(new[] { "git", "-C", cwd, "rev-parse", "--show-toplevel", "--abbrev-ref", "HEAD" },
            args.GetProperty("argv").EnumerateArray().Select(arg => arg.GetString()).ToArray());
        return id;
    }

    [TestMethod]
    public async Task LocalAndRemoteTwinsAtTheSameForegroundCwdUseTheirOwnCheckout()
    {
        const string cwd = "/src/shared checkout/worktree/nested folder";
        using var p = new Peer();
        await using var s = await Open(p, [Terminal(Local, "/launch/local", cwd), Terminal(Remote, "/launch/remote", cwd)], remote: true);
        int localDoc = await p.ReadDocument(), remoteDoc = await p.ReadDocument(MachineId);
        await p.Fence(); // A known cwd without a layout is not a reason to probe.
        var space = Space("sp1", Local); // Both documents use machine-local terminal IDs.
        await p.Reply(localDoc, Peer.Layout(space));
        int local = await Probe(p, cwd);
        await p.Reply(remoteDoc, Peer.Layout(space));
        int remote = await Probe(p, cwd, MachineId);
        Assert.AreNotEqual(local, remote);

        await Checkout(p, remote, "/src/shared checkout/worktree", "HEAD"); await p.Fence();
        Assert.AreEqual("worktree", Name(s, Remote)); Assert.AreEqual("nested folder", Name(s, Local));
        await Checkout(p, local, "/src/shared checkout", "topic/local"); await p.Fence();
        Assert.AreEqual("shared checkout", Name(s, Local)); Assert.AreEqual("worktree", Name(s, Remote));
    }

    [TestMethod]
    [DataRow("sp0123456789abcdef0123456789abcdef")]
    [DataRow("external-project")]
    public async Task AdoptionLabelsUseTheRemoteCheckoutBeforeAndAfterDocumentPublication(string spaceId)
    {
        const string cwd = "/remote/repo/src";
        var labels = new Dictionary<string, string> { ["porchlight.space"] = spaceId };
        using var p = new Peer();
        await using var s = await Open(p, [Terminal("t2", "/local/twin"),
            new { address = "studio/t3", state = "live", cwd = "/later", labels },
            new { address = "studio/t2", state = "live", cwd = "/launch", foreground = Foreground(cwd), labels }], remote: true);
        int localDoc = await p.ReadDocument(), remoteDoc = await p.ReadDocument(MachineId);
        int probe = await Probe(p, cwd, MachineId);
        Assert.AreEqual("src", Name(s, "studio/t2"));
        await Checkout(p, probe, "/remote/repo"); await p.Fence();
        Assert.AreEqual("repo", Name(s, "studio/t2")); Assert.AreEqual("repo", Name(s, "studio/t3"));
        Assert.IsFalse(s.Directory.Terminals.Any(t => t.Address == "t2"));

        await p.Reply(localDoc, Peer.Layout());
        await p.Reply(remoteDoc, Peer.Layout(Space(spaceId, "t2", "t3")));
        await p.Fence(); // Same owner/folder: no second probe, no document write.
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        Assert.IsFalse(s.Directory.AwaitingLayout(remote));
        Assert.AreEqual("repo", s.Directory.SpacesFor(remote).Single().DisplayName);
    }

    [TestMethod]
    public async Task AliasReassignmentOnlyLoadsMetadataForTheReplacementOwner()
    {
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Terminal(Remote, "/one/src")], docs: true, remote: true,
            exec: true, save: true, terminalGet: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(MachineId), Peer.Layout(Space("work", Local)));
        await Checkout(p, await Probe(p, "/one/src", MachineId), "/one"); await p.Fence();
        await using var mux = new HerdrCoreMultiplexer(s);
        var original = await p.Attach(mux, address: Remote);
        await p.TerminalEvent(81, Remote, "removed", null); await p.Call("machine.list");
        await p.TerminalEvent(82, "studio/t2", "created", new { address = "studio/t2", state = "live", cwd = "/two/src", labels = Peer.Labels });
        await p.Fence(); Assert.AreEqual(Remote, s.Directory.Terminals.Single().Address);
        await p.ReplyMachines(Peer.Machine(id: "replacement"));
        int read = await p.ReadDocument("replacement");
        Assert.IsEmpty(await p.Expect(4, 2)); await p.Write(4, 2, []);
        Assert.AreEqual(AttachmentEndKind.Detached, (await original.Completion).Kind);
        int probe = await Probe(p, "/two/src", "replacement");
        await p.Reply(read, Peer.Layout(Space("work", "t2")));
        await Checkout(p, probe, "/two"); await p.Fence();
        Assert.AreEqual(new TerminalRef("replacement", "t2"), s.Directory.Terminals.Single().Target);
        Assert.AreEqual("two", Name(s, "studio/t2"));
    }

    [TestMethod, DataRow("a"), DataRow("c")]
    public async Task DistinctIdSwapOrChainNeverProjectsTheOtherOwnersMirror(string rightAlias)
    {
        using var p = new Peer();
        static object Root(string address, string space) => new {
            address, state = "live", cwd = $"/{space}/src", status = new { state = "working", app = "pi" },
            labels = new Dictionary<string, string> { ["porchlight.space"] = space }
        };
        var opening = p.Open();
        await p.Hello(machines: true, docs: true, save: true, exec: true, terminalGet: true);
        await p.ListMachines(Peer.Machine("a", "left"), Peer.Machine("b", "right"));
        await p.Reply((await p.Request("events.subscribe")).Id, new { channel = 9, seq = 80,
            terminals = new[] { Root("a/t1", "one"), Root("b/t2", "two") } });
        await using var s = await opening;
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument("left"), Peer.Layout(Space("one", "t1")));
        await p.Reply(await p.ReadDocument("right"), Peer.Layout(Space("two", "t2")));
        await Checkout(p, await Probe(p, "/one/src", "left"), "/one");
        await Checkout(p, await Probe(p, "/two/src", "right"), "/two"); await p.Fence();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        void Check(string left, string right)
        {
            Assert.AreEqual(2, s.Directory.Terminals.Count);
            Assert.AreEqual(2, mux.CurrentSnapshot.Agents.Length);
            Assert.AreEqual(left + "/t1", s.Directory.Terminals.Single(t => t.Target == new TerminalRef("left", "t1")).Address);
            Assert.AreEqual(right + "/t2", s.Directory.Terminals.Single(t => t.Target == new TerminalRef("right", "t2")).Address);
            Assert.AreEqual("one", Name(s, left + "/t1")); Assert.AreEqual("two", Name(s, right + "/t2"));
            Assert.IsEmpty(mux.DrainAttention());
        }
        Check("a", "b");
        var attached = await p.Attach(mux, address: "a/t1");
        await p.TerminalEvent(81, "b/t2", "removed", null); await p.Call("machine.list");
        await p.TerminalEvent(82, rightAlias + "/t2", "created", Root(rightAlias + "/t2", "two"));
        await p.Fence(); Check("a", "b");
        await p.TerminalEvent(83, "a/t1", "removed", null);
        await p.TerminalEvent(84, "b/t1", "created", Root("b/t1", "one"));
        await p.Fence(); Check("a", "b");
        await p.ReplyMachines(Peer.Machine("b", "left"), Peer.Machine(rightAlias, "right"));
        await p.Fence(); Check("b", rightAlias);
        await p.Detach(attached, 4);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task RenameKeepsLeasesLayoutsAndEvenExpiredCheckoutNamesWithoutWireChurn(bool eventsFirst)
    {
        const string cwd = "/work/repo/src", renamed = "office/" + Local;
        static object Child(string alias) => new { address = alias + "/t75", state = "live", parent = alias + "/" + Local };
        using var p = new Peer();
        await using var s = await p.OpenSnapshot([Terminal(Remote, cwd), Child(Alias)], docs: true, remote: true,
            exec: true, save: true, terminalGet: true);
        await p.ReplyLayout();
        await p.Reply(await p.ReadDocument(MachineId), Peer.Layout(Space("work", Local)));
        await Checkout(p, await Probe(p, cwd, MachineId), "/work/repo"); await p.Fence();
        Assert.AreEqual("repo", Name(s, Remote));
        await using var mux = new HerdrCoreMultiplexer(s);
        var root = await p.Attach(mux, address: Remote);
        var card = await p.Attach(mux, address: "studio/t75", channel: 5);
        p.Clock.Advance(TimeSpan.FromMinutes(2)); await p.Call("machine.list");
        async Task Echo()
        {
            await p.TerminalEvent(81, Remote, "removed", null);
            await p.TerminalEvent(82, "studio/t75", "removed", null);
            await p.TerminalEvent(83, renamed, "created", Terminal(renamed, cwd));
            await p.TerminalEvent(84, "office/t75", "created", Child("office"));
            await p.Fence();
        }
        if (eventsFirst) { await Echo(); Assert.AreEqual("repo", Name(s, Remote)); }
        await p.ReplyMachines(Peer.Machine("office"));
        await p.Fence();
        if (!eventsFirst) await Echo();
        Assert.AreEqual("repo", Name(s, renamed));
        Assert.AreEqual("office/t75", s.Directory.Backstage.Single().Address);
        root.SendInput([1]); card.SendInput([2]);
        CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 0));
        CollectionAssert.AreEqual(new byte[] { 2 }, await p.Expect(5, 0));
        await p.Detach(card, 5); await p.Detach(root, 4); await p.Fence();
    }

    [TestMethod]
    public async Task LayoutEditRechecksAnExpiredCheckoutOnItsOwnMachine()
    {
        using var p = new Peer();
        await using var s = await Open(p, [Terminal(Local, "/work/src")]);
        var work = Space("work", Local);
        await p.ReplyLayout(work);
        await Checkout(p, await Probe(p, "/work/src"), "/old"); await p.Fence();
        p.Clock.Advance(TimeSpan.FromMinutes(2));
        await p.Reply(await p.ChangedDocument(81), Peer.Layout(work));
        await Checkout(p, await Probe(p, "/work/src"), "/new"); await p.Fence();
        Assert.AreEqual("new", Name(s, Local));
    }

    [TestMethod]
    public async Task OnlyTheFirstLiveTerminalInStripOrderCanNameEachSpace()
    {
        using var p = new Peer();
        await using var s = await Open(p, [Terminal("t1", "/chosen/first"), Terminal("t2", "/other/second"),
            Terminal("t4", ""), Terminal("t5", "/other/known")]);
        await p.ReplyLayout(Space("work", "t9", "t2", "t1"), Space("unknown", "t3", "t4", "t5"));
        int first = await Probe(p, "/other/second"); // Saved order beats the snapshot; t9 is missing.
        Assert.AreEqual("second", Name(s, "t1"));
        await Checkout(p, first, "/other"); await p.Fence();
        Assert.AreEqual("other", Name(s, "t1")); Assert.AreEqual("other", Name(s, "t2"));
        Assert.AreEqual("layout-folder", Name(s, "t5"));
    }

    [TestMethod]
    public async Task LateReplyForOldForegroundCannotRenameTheCurrentCheckout()
    {
        using var p = new Peer();
        await using var s = await Open(p, [Terminal(Local, "/launch", "/old/repo/src")]);
        await p.ReplyLayout(Space("work", Local));
        int stale = await Probe(p, "/old/repo/src");
        byte[] change = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new {
            seq = 81, type = "foreground", terminal = Local, data = Foreground("/work/new checkout/lib") } }), 10];
        await p.Write(9, 0, change);
        int current = await Probe(p, "/work/new checkout/lib"); await p.Credit(9, change.Length);
        Assert.AreNotEqual(stale, current);
        await Checkout(p, current, "/work/new checkout"); await p.Fence();
        Assert.AreEqual("new checkout", Name(s, Local));
        await Checkout(p, stale, "/old/repo"); await p.Fence();
        Assert.AreEqual("new checkout", Name(s, Local));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task MissingExecOrRpcErrorKeepsTheForegroundFolder(bool advertised)
    {
        using var p = new Peer();
        await using var s = await Open(p, [Terminal(Local, "/launch", "/working/current folder")], exec: advertised);
        await p.ReplyLayout(Space("work", Local));
        if (advertised)
        {
            int id = await Probe(p, "/working/current folder");
            await p.Write(0, 0, JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id,
                error = new { code = -32601, message = "unsupported" } }));
        }
        await p.Fence(); // No exec without the capability, no retry or disconnect after an optional RPC error.
        Assert.AreEqual("current folder", Name(s, Local));
    }
}
