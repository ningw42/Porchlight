using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class SessionTests
{
    [TestMethod, DataRow(true,true), DataRow(true,false), DataRow(false,true), DataRow(false,false)]
    public async Task OrderedInputResizeAndCreditsAfterRender(bool hello, bool attach)
    {
        using var p = new Peer(); await using var s = await p.Connect(hello);
        Assert.AreEqual(Peer.Address,s.Directory.Terminals.Single().Address);
        await using var mux = new HerdrCoreMultiplexer(s);
        using var rendered = new BlockedOutput();
        var lease = mux.Attach(mux.SessionId(), new(27, 92), rendered);
        var (id,q) = await p.Request("terminal.attach");
        Assert.AreEqual(Peer.Address,q.GetProperty("terminal").GetString()); Assert.AreEqual(92,q.GetProperty("cols").GetInt32());
        Assert.AreEqual(27,q.GetProperty("rows").GetInt32()); Assert.AreEqual(2000,q.GetProperty("history").GetInt32());
        Assert.IsFalse(q.GetProperty("observe").GetBoolean());
        byte[] input = [27, 91, 99]; lease.SendInput(input); input[0] = 0;
        lease.Resize(new(0x103,0x201)); await p.Attached(id,auto:attach); Assert.IsTrue(await lease.Ready);
        CollectionAssert.AreEqual(new byte[]{27,91,99}, await p.Expect(4,0));
        CollectionAssert.AreEqual(new byte[]{1,2,3,1},await p.Expect(4,3));
        await p.Write(4,0,[0xe2]);
        await rendered.Entered.WaitAsync(TimeSpan.FromSeconds(4));
        try {
            lease.SendAutomaticReply([27,91,99]); lease.Focus(false); // fence: no credit yet
            CollectionAssert.AreEqual(new byte[]{27,91,99},await p.Expect(4,hello && attach ? (byte)6 : (byte)0));
            CollectionAssert.AreEqual(new byte[]{0},await p.Expect(4,4));
        } finally { rendered.Release(); }
        await p.Credit(4,1);
        await p.Write(4,0,[0x82,0xac]); await p.Credit(4,2);
        CollectionAssert.AreEqual("€"u8.ToArray(), rendered.Bytes);
        lease.SendInput([1]); var dispose = s.DisposeAsync().AsTask(); lease.SendInput([2]);
        CollectionAssert.AreEqual(new byte[]{1},await p.Expect(4,0)); Assert.IsEmpty(await p.Expect(4,2));
        await p.Write(4,2,[]); await dispose.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.AreEqual(AttachmentEndKind.Detached,(await lease.Completion).Kind); Assert.AreEqual(EndKind.Detached,(await s.Completion).Kind);
    }

    [TestMethod]
    public async Task SnapshotRace_SplitEventsAndMissedReplaceOnlyLocalLiveList()
    {
        using var p = new Peer(); var connecting = p.Open();
        await p.Hello(); await p.Call("events.subscribe");
        var stale = Line("event",new {seq=80, type="removed", terminal=Peer.Address});
        await p.Write(9,0,stale[..8]); await p.Subscribe(); await p.Credit(9,8);
        await using var s = await connecting;
        await using var mux = new HerdrCoreMultiplexer(s);
        var missing = mux.Attach(new("session/other/t10"), new(20, 80), new TestOutput());
        Assert.AreEqual(AttachmentEndKind.Unavailable, (await missing.Completion).Kind);
        var created = Line("event",new {seq=81,type="created",terminal="t8",data=Peer.Owned("t8")});
        byte[] rest = [..stale[8..],..created]; await p.Write(9,0,rest); await p.Credit(9,rest.Length);
        Assert.AreEqual(2,s.Directory.Terminals.Count);
        var finished = Line("event",new {seq=82,type="finished",terminal="t8"}); await p.Write(9,0,finished); await p.Credit(9,finished.Length);
        Assert.AreEqual(Peer.Address,s.Directory.Terminals.Single().Address);
        var missed = Line("missed",new {seq=99,terminals=new[]{Peer.Owned("t11")} }); await p.Write(9,0,missed); await p.Credit(9,missed.Length);
        Assert.AreEqual("t11",s.Directory.Terminals.Single().Address);
        var older = Line("missed",new {seq=80,terminals=new[]{Peer.Owned()} }); await p.Write(9,0,older); await p.Credit(9,older.Length);
        Assert.AreEqual("t11",s.Directory.Terminals.Single().Address);
    }
    static byte[] Line(string method,object args) => [..JsonSerializer.SerializeToUtf8Bytes(new {jsonrpc="2.0",method,@params=args}),10];

    [TestMethod, DataRow("exit",AttachmentEndKind.Exited), DataRow("killed",AttachmentEndKind.Exited), DataRow("holder_lost",AttachmentEndKind.Disconnected),
     DataRow("server_stop",AttachmentEndKind.Disconnected), DataRow("eof",AttachmentEndKind.Disconnected), DataRow("empty",AttachmentEndKind.Disconnected),
     DataRow("malformed",AttachmentEndKind.Disconnected), DataRow("oversize",AttachmentEndKind.Disconnected)]
    public async Task OnlyExplicitProcessCloseMeansExit(string mode, AttachmentEndKind expected)
    {
        using var p = new Peer(); await using var s = await p.Connect();
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = await p.Attach(mux);
        switch(mode) {
            case "exit": await p.Write(4,2,"{\"reason\":\"exited\",\"exit_code\":7}"u8.ToArray()); break;
            case "killed": await p.Write(4,2,"{\"reason\":\"killed\"}"u8.ToArray()); break;
            case "holder_lost" or "server_stop": await p.Write(4,2,JsonSerializer.SerializeToUtf8Bytes(new {reason=mode})); break;
            case "malformed": await p.Write(4,2,"{\"reason\":false}"u8.ToArray()); break;
            case "empty": await p.Write(4,2,[]); break;
            case "oversize": await p.Write(4,0,[],(16<<20)+1); break;
            case "eof": p.Dispose(); break;
        }
        var result = await lease.Completion.WaitAsync(TimeSpan.FromSeconds(4)); Assert.AreEqual(expected,result.Kind);
        if (mode == "exit") StringAssert.Contains(result.Message,"7");
        if (expected == AttachmentEndKind.Exited || mode is "holder_lost" or "server_stop") await p.Fence();
        else Assert.AreEqual(EndKind.Disconnected,(await s.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
    }

    [TestMethod]
    public async Task ClosingDuringAttachDoesNotWaitForRpcOrReportExit()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput()); await p.Call("terminal.attach");
        await s.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.IsFalse(await lease.Ready); Assert.AreEqual(AttachmentEndKind.Detached,(await lease.Completion).Kind);
        Assert.AreEqual(EndKind.Detached,(await s.Completion).Kind);
    }
    [TestMethod]
    public async Task MissingDetachAckIsBoundedAndNotProgramExit()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = await p.Attach(mux);
        var close = s.DisposeAsync(); await p.Expect(4,2); p.Clock.Advance(TimeSpan.FromSeconds(2));
        await close.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(AttachmentEndKind.Detached,(await lease.Completion).Kind); Assert.AreEqual(EndKind.Detached,(await s.Completion).Kind);
    }
    [TestMethod, DataRow(4,"t99",false), DataRow(0,Peer.Address,false), DataRow(9,Peer.Address,false), DataRow(9,Peer.Address,true)]
    public async Task InvalidAttachIdentityOrChannelFailsClosed(int channel, string address, bool disposeBeforeReply)
    {
        using var p = new Peer(); await using var s = await p.Connect();
        await using var mux = new HerdrCoreMultiplexer(s);
        var lease = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput()); lease.SendInput([65]);
        int id = (await p.Request("terminal.attach")).Id;
        var closing = disposeBeforeReply ? lease.DisposeAsync().AsTask() : Task.CompletedTask;
        await p.Attached(id,(uint)channel,address);
        Assert.IsFalse(await lease.Ready.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.AreEqual(AttachmentEndKind.Disconnected,(await lease.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        Assert.AreEqual(EndKind.Disconnected,(await s.Completion.WaitAsync(TimeSpan.FromSeconds(4))).Kind);
        await closing.WaitAsync(TimeSpan.FromSeconds(4));
        await p.ExpectEnd(); // neither the queued byte nor even CLOSE may be sent on this unvalidated channel
    }
    [TestMethod]
    public async Task SlowHelloHonorsWindowCancellation()
    {
        using var p = new Peer(); using var cancel = new CancellationTokenSource();
        var connecting = p.Open(cancel.Token);
        await p.Hello(); await p.Call("events.subscribe"); cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task RejectsMissingOrNumericHelloVersionBeforeSubscribing(bool missing)
    {
        using var p = new Peer();
        var connecting = p.Open();
        await p.Hello(customize: hello => {
            if (missing) hello.Remove("version");
            else hello["version"] = 1;
        });
        await p.ExpectEnd();
        await Assert.ThrowsExactlyAsync<CoreException>(() => connecting);
    }

    [TestMethod]
    public async Task AcceptsNullHelloVersion()
    {
        using var p = new Peer();
        var connecting = p.Open();
        await p.Hello(customize: hello => hello["version"] = null);
        await p.Call("events.subscribe");
        await p.Subscribe();
        await using var session = await connecting;
        Assert.AreEqual(Peer.Address, session.Directory.Terminals.Single().Address);
    }

    [TestMethod]
    public async Task RejectUnnegotiatedGeneration()
    {
        using var p = new Peer(); var connecting = p.Open(); await p.Hello(generation:2);
        var ex = await Assert.ThrowsExactlyAsync<CoreException>(() => connecting);
        StringAssert.Contains(ex.Message,"generation 1");
    }
}
