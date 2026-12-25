using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class AttachmentTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task DisplayValidationDoesNotRequireAGateway()
    {
        var io = new LaunchIo(_ => null, _ => null, (_, _, _) => Task.FromResult<Stream?>(null),
            (_, _, _) => throw new InvalidOperationException());
        await using IMultiplexer mux = HerdrCoreMultiplexer.Open(new(Pipe: @"\\.\pipe\unused"), io, TimeProvider.System);
        await mux.DisposeAsync();
        var display = new TerminalDisplay(default, default, default);
        var size = new TerminalSize(24, 80);
        var pane = new TerminalSessionId("opaque");
        var output = new TestOutput();
        Assert.ThrowsExactly<ArgumentNullException>(() => mux.SetLaunchDisplay(null!));
        mux.SetLaunchDisplay(display);
        Assert.ThrowsExactly<ArgumentException>(() => mux.Attach(default, size, output, display));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mux.Attach(pane, default, output, display));
        Assert.ThrowsExactly<ArgumentNullException>(() => mux.Attach(pane, size, null!, display));
        await Rejected(mux.Attach(pane, size, output, display), AttachmentEndKind.Disconnected);
    }

    [TestMethod]
    public async Task ConnectingRejectsWithoutWaitingForNegotiation()
    {
        using var p = new Peer();
        var io = new LaunchIo(_ => null, _ => null, (_, _, ct) => p.OpenStreamAsync(ct)!,
            (_, _, _) => throw new InvalidOperationException());
        await using IMultiplexer mux = HerdrCoreMultiplexer.Open(new(Pipe: p.PipePath), io, p.Clock);
        await p.ReadHelloRequestAsync();
        Assert.AreEqual(ConnectionState.Connecting, mux.CurrentSnapshot.Connection);
        await Rejected(mux.Attach(new("session/peer/t74"), new(24, 80), new TestOutput()), AttachmentEndKind.Disconnected);
    }

    [TestMethod]
    public async Task RejectedAttemptsAreAlreadyEndedButMisuseStillThrows()
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        var size = new TerminalSize(24, 80);
        var pane = mux.CurrentSnapshot.Sessions.Keys.Single();
        var output = new TestOutput();
        Assert.ThrowsExactly<ArgumentException>(() => mux.Attach(default, size, output));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mux.Attach(pane, default, output));
        Assert.ThrowsExactly<ArgumentNullException>(() => mux.Attach(pane, size, null!));
        foreach (string token in new[] { "foreign", "tab/peer/t74", "session//t1", "session/peer/bad", "session/unknown/t1", "session/peer/t1" })
            await Rejected(mux.Attach(new(token), size, output), AttachmentEndKind.Unavailable);
        await p.Fence();
        await mux.DisposeAsync();
        await Rejected(mux.Attach(pane, size, output), AttachmentEndKind.Disconnected);
        Assert.IsEmpty(output.Bytes);
        Assert.AreEqual(0, output.Flushes);
    }

    [TestMethod]
    public async Task StoppingTakesPrecedenceOverMalformedAndUnknownSessionTokens()
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        await p.Attach(mux);
        var shutdown = mux.DisposeAsync().AsTask();
        await p.Expect(4, 2);
        try
        {
            Assert.AreEqual(ConnectionState.Connected, mux.CurrentSnapshot.Connection);
            var size = new TerminalSize(24, 80);
            var output = new TestOutput();
            Assert.ThrowsExactly<ArgumentException>(() => mux.Attach(default, size, output));
            await Rejected(mux.Attach(new("foreign"), size, output), AttachmentEndKind.Disconnected);
            await Rejected(mux.Attach(new("session/unknown/t1"), size, output), AttachmentEndKind.Disconnected);
        }
        finally { await p.Write(4, 2, []); }
        await shutdown.WaitAsync(Limit);
    }

    static async Task Rejected(ITerminalAttachment lease, AttachmentEndKind kind)
    {
        Assert.IsTrue(lease.IsEnding);
        Assert.IsTrue(lease.Ready.IsCompletedSuccessfully && !await lease.Ready);
        Assert.IsTrue(lease.Completion.IsCompletedSuccessfully);
        Assert.AreEqual(kind, (await lease.Completion).Kind);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => lease.Resize(default));
        Assert.ThrowsExactly<ArgumentNullException>(() => lease.UpdateDisplay(null!));
        lease.UpdateDisplay(new(default, default, default));
        lease.SendInput([1]); lease.SendAutomaticReply([2]); lease.Resize(new(1, 1)); lease.Focus(true);
        await lease.DisposeAsync();
    }

    [TestMethod]
    public async Task CompleteDisplayChangesShareTheCommandQueueAcrossGrant()
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        var initial = new TerminalDisplay(new(205, 214, 244), new(30, 30, 46), new(0, 14, 255), new(9, 21));
        var lease = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput(), initial);
        var (id, args) = await p.Request("terminal.attach");
        CheckDisplay(args.GetProperty("display"), "#1e1e2e", 9, 21);
        Assert.ThrowsExactly<ArgumentNullException>(() => lease.UpdateDisplay(null!));
        lease.UpdateDisplay(initial);
        lease.SendInput("a"u8);
        var lighter = initial with { Background = new(239, 241, 245), Cell = null };
        lease.UpdateDisplay(lighter);
        lease.UpdateDisplay(lighter);
        lease.SendAutomaticReply("b"u8);
        lease.Resize(new(25, 90));
        await p.Fence();
        await p.Attached(id);
        Assert.IsTrue(await lease.Ready.WaitAsync(Limit));
        lease.UpdateDisplay(lighter with { Cell = new(12, 24) });
        lease.UpdateDisplay(lighter);
        lease.Focus(true);
        CollectionAssert.AreEqual("a"u8.ToArray(), await p.Expect(4, 0));
        CheckDisplay(JsonSerializer.Deserialize<JsonElement>(await p.Expect(4, 5)), "#eff1f5", 9, 21);
        CollectionAssert.AreEqual("b"u8.ToArray(), await p.Expect(4, 6));
        CollectionAssert.AreEqual(new byte[] { 90, 0, 25, 0 }, await p.Expect(4, 3));
        CheckDisplay(JsonSerializer.Deserialize<JsonElement>(await p.Expect(4, 5)), "#eff1f5", 12, 24);
        CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 4));
        await p.Detach(lease, 4);

        static void CheckDisplay(JsonElement display, string background, int width, int height)
        {
            Assert.AreEqual("#cdd6f4", display.GetProperty("fg").GetString());
            Assert.AreEqual(background, display.GetProperty("bg").GetString());
            Assert.AreEqual("#000eff", display.GetProperty("cursor").GetString());
            CollectionAssert.AreEqual(new[] { width, height }, display.GetProperty("cell").Deserialize<int[]>());
        }
    }

    [TestMethod, DataRow(false, false), DataRow(false, true), DataRow(true, false), DataRow(true, true)]
    public async Task CommandsSpanTheGrantAndRepliesFromWritePrecedeCredit(bool hello, bool grant)
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect(auto: hello));
        ITerminalAttachment? lease = null;
        var output = new TestOutput(bytes => lease!.SendAutomaticReply(bytes));
        lease = mux.Attach(mux.SessionId(), new(27, 92), output);
        Assert.IsFalse(lease.IsEnding);
        Assert.IsFalse(lease.Ready.IsCompleted);
        var (id, args) = await p.Request("terminal.attach");
        Assert.AreEqual(27, args.GetProperty("rows").GetInt32());
        Assert.AreEqual(92, args.GetProperty("cols").GetInt32());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => lease.Resize(default));
        byte[] input = [1, 2];
        lease.SendInput(input);
        input[0] = 3;
        lease.Focus(true);
        lease.SendAutomaticReply(input);
        input[0] = 4;
        var size = new TerminalSize(0x103, 0x201);
        lease.Resize(size);
        await p.Fence();
        await p.Attached(id, auto: grant);
        Assert.IsTrue(await lease.Ready.WaitAsync(Limit));
        lease.SendInput([]); lease.SendAutomaticReply([]);
        lease.Resize(size); lease.Focus(false);
        byte replyKind = hello && grant ? (byte)6 : (byte)0;
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, await p.Expect(4, 0));
        CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 4));
        CollectionAssert.AreEqual(new byte[] { 3, 2 }, await p.Expect(4, replyKind));
        for (int i = 0; i < 2; i++) CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 1 }, await p.Expect(4, 3));
        CollectionAssert.AreEqual(new byte[] { 0 }, await p.Expect(4, 4));

        await p.Write(4, 0, []);
        byte[] raw = [0xff, 0, 0xe2];
        await p.Write(4, 0, raw);
        CollectionAssert.AreEqual(raw, await p.Expect(4, replyKind));
        await p.Credit(4, raw.Length);
        await p.Detach(lease, 4);
        CollectionAssert.AreEqual(raw, output.Bytes);
        Assert.AreEqual(0, output.Flushes);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => lease.Resize(default));
    }

    [TestMethod]
    public async Task VisitedRootsAndOneChildStreamIndependentlyAndCloseTogether()
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned("t8"), Peer.Owned(remote),
            AttachmentPeer.Child("t6"), AttachmentPeer.Child("t7")], remote: true);
        var local = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        int received = 0;
        var remoteDisplay = new TerminalDisplay(default, new(30, 30, 46), default, new(8, 18));
        var background = mux.Attach(mux.SessionId("studio/t74"), new(30, 90), new TestOutput(bytes => received += bytes.Length), remoteDisplay);
        var other = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        var card = mux.Attach(mux.SessionId("t6"), new(24, 80), new TestOutput());
        var first = await p.Request("terminal.attach");
        var second = await p.Request("terminal.attach");
        Assert.IsFalse(first.Args.TryGetProperty("display", out _));
        Assert.AreEqual(Peer.Studio + "/t74", second.Args.GetProperty("terminal").GetString());
        Assert.AreEqual("#1e1e2e", second.Args.GetProperty("display").GetProperty("bg").GetString());
        var third = await p.Request("terminal.attach");
        var fourth = await p.Request("terminal.attach");
        await Rejected(mux.Attach(mux.SessionId("studio/t74"), new(24, 80), new TestOutput()), AttachmentEndKind.Unavailable);
        await Rejected(mux.Attach(mux.SessionId("t7"), new(24, 80), new TestOutput()), AttachmentEndKind.Unavailable);
        await p.Attached(third.Id, 6, "t8", auto: false);
        await p.Attached(fourth.Id, 7, "t6");
        await p.Attached(second.Id, 5, remote);
        await p.Attached(first.Id);
        foreach (var lease in new[] { local, background, other, card }) Assert.IsTrue(await lease.Ready.WaitAsync(Limit));

        var colors = new TerminalDisplay(default, new(239, 241, 245), default);
        local.UpdateDisplay(colors);
        background.UpdateDisplay(colors);
        Assert.IsFalse(JsonSerializer.Deserialize<JsonElement>(await p.Expect(4, 5)).TryGetProperty("cell", out _));
        var remoteFacts = JsonSerializer.Deserialize<JsonElement>(await p.Expect(5, 5));
        CollectionAssert.AreEqual(new[] { 8, 18 }, remoteFacts.GetProperty("cell").Deserialize<int[]>());

        byte[] block = new byte[16 * 1024];
        for (int i = 0; i < 33; ++i)
        {
            await p.Write(5, 0, block); await p.Credit(5, block.Length);
            if (i == 16)
            {
                await p.Write(4, 0, "ok"u8.ToArray()); await p.Credit(4, 2);
                await p.Fence();
            }
        }
        Assert.AreEqual(33 * block.Length, received);
        background.SendAutomaticReply("r"u8); other.SendInput("u"u8);
        local.Focus(true); card.Resize(new(20, 70));
        CollectionAssert.AreEqual("r"u8.ToArray(), await p.Expect(5, 6));
        CollectionAssert.AreEqual("u"u8.ToArray(), await p.Expect(6, 0));
        CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(4, 4));
        CollectionAssert.AreEqual(new byte[] { 70, 0, 20, 0 }, await p.Expect(7, 3));

        var shutdown = mux.DisposeAsync().AsTask();
        for (uint ch = 4; ch <= 7; ++ch) Assert.IsEmpty(await p.Expect(ch, 2));
        for (uint ch = 7; ch >= 4; --ch) await p.Write(ch, 2, []);
        await shutdown.WaitAsync(Limit);
        foreach (var lease in new[] { local, background, other, card })
            Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Detached, null), await lease.Completion);
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        Assert.IsFalse(string.IsNullOrWhiteSpace(mux.CurrentSnapshot.Status));
    }

    [TestMethod]
    public async Task ABackstageRequestSuppressesWatchBeforeAndAfterGrant()
    {
        using var p = new Peer();
        var root = new {
            address = Peer.Address, state = "live", status = new { app = "pi", state = "idle" }, turn = 1,
            labels = new Dictionary<string, string> { ["porchlight.space"] = "work", ["porchlight.seen"] = "0" }
        };
        await using var mux = await p.OpenMultiplexer([root, AttachmentPeer.Child("studio/t8")], remote: true);
        var pane = await p.Attach(mux);
        var target = mux.SessionId();
        var changes = mux.Observe();
        mux.Watch(target);
        Assert.AreEqual(Multiplexer.AgentStatus.Idle, (await changes()).Agents.Single().Status);
        var card = mux.Attach(mux.CurrentSnapshot.Backstage.Single().SessionId, new(24, 80), new TestOutput());
        var (id, _) = await p.Request("terminal.attach");
        Assert.AreEqual(Multiplexer.AgentStatus.Done, (await changes()).Agents.Single().Status);
        mux.Watch(target);
        await p.Attached(id, 7, "studio/t8");
        Assert.IsTrue(await card.Ready.WaitAsync(Limit));
        mux.Watch(target);
        Assert.AreEqual(Multiplexer.AgentStatus.Done, mux.CurrentSnapshot.Agents.Single().Status);
        await p.Detach(card, 7);
        mux.Watch(target);
        Assert.AreEqual(Multiplexer.AgentStatus.Idle, (await changes()).Agents.Single().Status);
        await p.Detach(pane, 4);
    }

    [TestMethod, DataRow("exited"), DataRow("killed")]
    public async Task BlockedBackgroundRendererDoesNotDelayGrantsSiblingCreditOrCatalogEvents(string reason)
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput();
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned("t8")]);
        var hidden = await p.Attach(mux, renderer);
        ITerminalAttachment sibling;
        try
        {
            await p.Write(4, 0, "first"u8.ToArray()); await renderer.Entered.WaitAsync(Limit);
            sibling = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
            await p.Write(4, 0, [.. "second"u8, 0xe2]);
            await p.Attached((await p.Request("terminal.attach")).Id, 5, "t8");
            Assert.IsTrue(await sibling.Ready.WaitAsync(TimeSpan.FromSeconds(2)));
            await p.Write(5, 0, [65]); await p.Credit(5, 1);
            await p.TerminalEvent(81, "t10", "created", Peer.Owned("t10"));
            Assert.IsTrue(mux.CurrentSnapshot.Sessions.Values.Any(t => t.DisplayLocator == "t10"));
            await p.Write(4, 2, JsonSerializer.SerializeToUtf8Bytes(new { reason }));
            await p.Fence();
            Assert.IsFalse(hidden.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(AttachmentEndKind.Exited, (await hidden.Completion.WaitAsync(Limit)).Kind);
        CollectionAssert.AreEqual((byte[])[.. "firstsecond"u8, 0xe2], renderer.Bytes);
        Assert.AreEqual(1, renderer.Flushes);
        await p.Detach(sibling, 5);
    }

    [TestMethod, DataRow("exited", true), DataRow("killed", false)]
    public async Task GatewayLossDuringExitDrainCannotReportATruncatedExit(string reason, bool queuedData)
    {
        using var p = new Peer();
        using var renderer = new BlockedOutput();
        var session = await p.Connect();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var lease = await p.Attach(mux, renderer);
        SessionEnd loss;
        try
        {
            await p.Write(4, 0, [.. "first"u8, 0xe2]);
            await renderer.Entered.WaitAsync(Limit);
            if (queuedData) await p.Write(4, 0, "queued"u8.ToArray());
            await p.Write(4, 2, JsonSerializer.SerializeToUtf8Bytes(new { reason }));
            await p.Fence(); // CLOSE was processed, but even the flush is still queued.
            p.Dispose();
            loss = await session.GatewayEnded.WaitAsync(Limit);
            Assert.AreEqual(EndKind.Disconnected, loss.Kind);
            Assert.IsFalse(lease.Completion.IsCompleted);
        }
        finally { renderer.Release(); }
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Disconnected, loss.Message), await lease.Completion.WaitAsync(Limit));
        CollectionAssert.AreEqual((byte[])[.. "first"u8, 0xe2], renderer.Bytes);
        Assert.AreEqual(0, renderer.Flushes);
    }

    [TestMethod]
    public async Task TwoViewsOfLocalAndRemoteTwinsKeepIndependentStreamsOnOnePipe()
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), AttachmentPeer.Child(remote)], remote: true);
        var local = new TestOutput(); var card = new TestOutput();
        var workspace = mux.Attach(mux.SessionId(), new(24, 80), local);
        var auxiliary = mux.Attach(mux.SessionId("studio/t74"), new(20, 60), card);
        var (a, localArgs) = await p.Request("terminal.attach");
        var (b, remoteArgs) = await p.Request("terminal.attach");
        Assert.AreEqual(Peer.Address, localArgs.GetProperty("terminal").GetString());
        Assert.AreEqual(Peer.Studio + "/t74", remoteArgs.GetProperty("terminal").GetString());
        await Rejected(mux.Attach(mux.SessionId("studio/t74"), new(10, 20), new TestOutput()), AttachmentEndKind.Unavailable);
        workspace.SendAutomaticReply("a"u8);
        auxiliary.SendAutomaticReply("b"u8);
        await p.Attached(b, 7, remote, auto: false);
        CollectionAssert.AreEqual("b"u8.ToArray(), await p.Expect(7, 0));
        await p.Attached(a);
        CollectionAssert.AreEqual("a"u8.ToArray(), await p.Expect(4, 6));
        workspace.Resize(new(20, 90)); auxiliary.Focus(true); auxiliary.Resize(new(30, 100));
        CollectionAssert.AreEqual(new byte[] { 90, 0, 20, 0 }, await p.Expect(4, 3));
        CollectionAssert.AreEqual(new byte[] { 1 }, await p.Expect(7, 4));
        CollectionAssert.AreEqual(new byte[] { 100, 0, 30, 0 }, await p.Expect(7, 3));
        await p.Write(4, 0, [0xe2]); await p.Credit(4, 1);
        await p.Write(7, 0, "remote"u8.ToArray()); await p.Credit(7, 6);
        await p.Detach(auxiliary, 7); LateCallbacks(auxiliary);
        await p.Write(4, 0, [0x82, 0xac]); await p.Credit(4, 2);
        CollectionAssert.AreEqual(new byte[] { 0xe2, 0x82, 0xac }, local.Bytes);
        CollectionAssert.AreEqual("remote"u8.ToArray(), card.Bytes);
        await p.Detach(workspace, 4);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ShutdownClosesBothChannelsWithoutWaitingForTheFirstAck(bool granted)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), AttachmentPeer.Child()]);
        var workspace = await p.Attach(mux);
        var auxiliary = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        if (granted) { await p.Attached(id, 7, "t8"); Assert.IsTrue(await auxiliary.Ready); }
        var shutdown = mux.DisposeAsync().AsTask();
        Assert.IsEmpty(await p.Expect(4, 2));
        if (!granted) await p.Attached(id, 7, "t8"); // crosses the workspace CLOSE
        Assert.IsEmpty(await p.Expect(7, 2));
        await p.Write(7, 2, []);
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Detached, null), await auxiliary.Completion.WaitAsync(Limit));
        Assert.IsFalse(workspace.Completion.IsCompleted);
        await p.Write(4, 2, []); await shutdown.WaitAsync(Limit);
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Detached, null), await workspace.Completion);
        await p.ExpectEnd();
    }

    [TestMethod, DataRow(true, false), DataRow(false, false), DataRow(true, true), DataRow(false, true)]
    public async Task LateGrantOrAckAfterTimeoutCannotDisturbTheOtherChannel(bool granted, bool backstage)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), backstage ? AttachmentPeer.Child() : Peer.Owned("t8")]);
        var output = new TestOutput();
        var expiring = mux.Attach(mux.SessionId("t8"), new(24, 80), output);
        int id = (await p.Request("terminal.attach")).Id;
        var workspace = await p.Attach(mux); // granting this cannot disarm the other timer
        if (granted)
        {
            await p.Attached(id, 7, "t8"); Assert.IsTrue(await expiring.Ready);
            _ = expiring.DisposeAsync(); Assert.IsEmpty(await p.Expect(7, 2));
        }
        else expiring.UpdateDisplay(new(default, default, default, new(7, 14)));
        p.Clock.Advance(TimeSpan.FromSeconds(granted ? 2 : 10));
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await expiring.Completion.WaitAsync(Limit)).Kind);
        Assert.AreEqual(granted, await expiring.Ready);
        await Rejected(mux.Attach(mux.SessionId("t8"), new(30, 90), new TestOutput()), AttachmentEndKind.Unavailable);
        workspace.SendInput("live"u8); CollectionAssert.AreEqual("live"u8.ToArray(), await p.Expect(4, 0));
        if (!granted) { await p.Attached(id, 7, "t8"); Assert.IsEmpty(await p.Expect(7, 2)); }
        await p.Write(7, 0, "late"u8.ToArray()); await p.Write(7, 2, []); await p.Fence();
        Assert.IsEmpty(output.Bytes);
        var next = mux.Attach(mux.SessionId("t8"), new(30, 90), new TestOutput());
        await p.Attached((await p.Request("terminal.attach")).Id, 7, "t8"); Assert.IsTrue(await next.Ready);
        Assert.ThrowsExactly<ArgumentNullException>(() => expiring.UpdateDisplay(null!));
        expiring.UpdateDisplay(new(default, new(1, 2, 3), default));
        next.UpdateDisplay(new(default, default, default));
        var facts = JsonSerializer.Deserialize<JsonElement>(await p.Expect(7, 5));
        Assert.AreEqual("#000000", facts.GetProperty("bg").GetString());
        Assert.IsFalse(facts.TryGetProperty("cell", out _));
        await p.Detach(next, 7); await p.Detach(workspace, 4);
    }

    [TestMethod, DataRow("close"), DataRow("shutdown"), DataRow("disconnect")]
    public async Task BlockedRendererKeepsItsDetachTimeoutAcrossLaterEnds(string next)
    {
        using var renderer = new BlockedOutput();
        using var p = new Peer();
        var session = await p.OpenSnapshot([Peer.Owned(), Peer.Owned("t8")], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var expiring = await p.Attach(mux, renderer);
        var sibling = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        try
        {
            await p.Attached((await p.Request("terminal.attach")).Id, 5, "t8");
            Assert.IsTrue(await sibling.Ready.WaitAsync(Limit));
            await p.Write(4, 0, "paint"u8.ToArray());
            await renderer.Entered.WaitAsync(Limit);
            _ = expiring.DisposeAsync();
            Assert.IsEmpty(await p.Expect(4, 2));
            p.Clock.Advance(TimeSpan.FromSeconds(2)); // The sibling keeps the pipe alive after timeout.
            if (next == "close")
            {
                await p.Write(4, 2, []);
                await p.Fence();
            }
            else if (next == "shutdown")
            {
                _ = mux.DisposeAsync();
                Assert.IsEmpty(await p.Expect(5, 2));
                await p.Write(5, 2, []);
                Assert.AreEqual(EndKind.Detached, (await session.GatewayEnded.WaitAsync(Limit)).Kind);
            }
            else
            {
                p.Dispose();
                Assert.AreEqual(EndKind.Disconnected, (await session.GatewayEnded.WaitAsync(Limit)).Kind);
            }
            Assert.IsFalse(expiring.Completion.IsCompleted);
            renderer.Release();
            var result = await expiring.Completion.WaitAsync(Limit);
            Assert.AreEqual(AttachmentEndKind.Disconnected, result.Kind);
            StringAssert.Contains(result.Message, "Detach was not confirmed");
        }
        finally { renderer.Release(); p.Dispose(); }
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task SolePendingGrantAfterDropClosesOnlyItsChannel(bool timeout)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned("studio/t74")], remote: true);
        p.AdvancePoll(); await p.Call("machine.list");
        var lease = mux.Attach(mux.SessionId("studio/t74"), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        lease.SendInput([1]);
        await p.ReplyMachines(Peer.Machine(state: "unreachable"));
        await p.Fence();
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        await p.Attached(id, address: "studio/t74");
        Assert.IsFalse(await lease.Ready.WaitAsync(Limit));
        Assert.IsEmpty(await p.Expect(4, 2));
        if (timeout)
        {
            p.Clock.Advance(TimeSpan.FromSeconds(1)); // The grant does not restart the detach deadline.
            Assert.AreEqual(AttachmentEndKind.Disconnected, (await lease.Completion.WaitAsync(Limit)).Kind);
        }
        else
        {
            await p.Write(4, 2, []);
            Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Detached, null), await lease.Completion.WaitAsync(Limit));
        }
        await p.PollRemote(Peer.Studio, "studio");
        Assert.AreEqual("studio/t74", mux.CurrentSnapshot.Sessions.Values.Single().DisplayLocator);
    }

    [TestMethod, DataRow("studio/t74"), DataRow("office/t74")]
    public async Task GrantDuringRenameAcceptsRequestOrCurrentAlias(string granted)
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned("studio/t74")], remote: true);
        p.AdvancePoll(); await p.Call("machine.list");
        var lease = mux.Attach(mux.SessionId("studio/t74"), new(24, 80), new TestOutput());
        var (id, args) = await p.Request("terminal.attach");
        Assert.AreEqual(Peer.Studio + "/t74", args.GetProperty("terminal").GetString());
        await p.ReplyMachines(Peer.Machine("office"));
        await p.Attached(id, address: granted);
        Assert.IsTrue(await lease.Ready.WaitAsync(Limit)); await p.Fence();
        Assert.AreEqual("office/t74", mux.CurrentSnapshot.Sessions.Values.Single().DisplayLocator);
        await p.Detach(lease, 4);
    }

    [TestMethod]
    public async Task ALocalChildOfAnAlreadyOfflineOriginIsNotAnUnknownSession()
    {
        using var p = new Peer();
        const string root = "studio/t74";
        var session = await p.OpenSnapshot([Peer.Owned(root), AttachmentPeer.Child("t8", root)], docs: false,
            machines: [Peer.Machine(state: "unreachable")]);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        Assert.IsEmpty(mux.CurrentSnapshot.Sessions);
        var child = new TerminalSessionId("session/peer/t8");
        var pane = new TerminalSessionId($"session/{Peer.Studio}/t74");
        var unknown = new TerminalSessionId($"session/{Peer.Studio}/t99");
        await Rejected(mux.Attach(child, new(24, 80), new TestOutput()), AttachmentEndKind.Detached);
        await Rejected(mux.Attach(pane, new(24, 80), new TestOutput()), AttachmentEndKind.Detached);
        await Rejected(mux.Attach(unknown, new(24, 80), new TestOutput()), AttachmentEndKind.Unavailable);
        await p.PollRemote(Peer.Studio, "studio");
        var card = await p.Attach(mux, address: "t8");
        await p.Detach(card, 4);
    }

    [TestMethod]
    public async Task ACardFollowsItsCurrentOriginAcrossAResync()
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned(remote), AttachmentPeer.Child()], remote: true);
        var target = mux.SessionId("t8");
        var card = await p.Attach(mux, address: "t8");
        await p.Missed(81, Peer.Owned(), Peer.Owned(remote), AttachmentPeer.Child("t8", remote));
        await p.ListMachines(Peer.Machine());
        await p.Fence();
        Assert.AreEqual(new MachineId(Peer.Studio), mux.CurrentSnapshot.FindBackstage(target)!.OriginMachineId);
        Assert.IsFalse(card.IsEnding);
        p.AdvancePoll();
        await p.ListMachines(Peer.Machine(state: "unreachable"));
        Assert.IsEmpty(await p.Expect(4, 2));
        await p.Write(4, 2, []);
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Detached, null), await card.Completion.WaitAsync(Limit));
        await Rejected(mux.Attach(target, new(24, 80), new TestOutput()), AttachmentEndKind.Detached);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ConnectedDisownmentAfterReparentingForgetsTheOfflineOrigin(bool backstage)
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), Peer.Owned(remote), AttachmentPeer.Child("t8", remote)], remote: true);
        var target = mux.SessionId("t8");
        await p.PollRemote(Peer.Studio, "studio", "unreachable");
        await Rejected(mux.Attach(target, new(24, 80), new TestOutput()), AttachmentEndKind.Detached);

        // The old origin stays offline. Only the placement changes, not the machine roster.
        await p.Missed(81, Peer.Owned(), Peer.Owned(remote), backstage ? AttachmentPeer.Child() : Peer.Owned("t8"));
        await p.ListMachines(Peer.Machine(state: "unreachable"));
        await p.Fence();
        var lease = await p.Attach(mux, address: "t8");
        int bytes = await p.WriteTerminalEvent(82, backstage ? Peer.Address : "t8", "labels", new { labels = new { } });
        Assert.IsEmpty(await p.Expect(4, 2));
        await p.Credit(9, bytes);
        await p.Write(4, 2, []);
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Unavailable, "Detached."), await lease.Completion.WaitAsync(Limit));
        await Rejected(mux.Attach(target, new(24, 80), new TestOutput()), AttachmentEndKind.Unavailable);
    }

    public enum Route { Pane, Execution, Origin }
    public enum Loss { Offline, Reassigned, Unplaced }

    [TestMethod]
    [DataRow(Loss.Offline, Route.Pane)]
    [DataRow(Loss.Reassigned, Route.Pane)]
    [DataRow(Loss.Unplaced, Route.Pane)]
    [DataRow(Loss.Offline, Route.Execution)]
    [DataRow(Loss.Reassigned, Route.Execution)]
    [DataRow(Loss.Offline, Route.Origin)]
    [DataRow(Loss.Reassigned, Route.Origin)]
    [DataRow(Loss.Unplaced, Route.Origin)]
    public async Task RouteLossIsSilentButConnectedDisownmentHasANotice(Loss loss, Route route)
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        string address = route == Route.Origin ? "t8" : remote;
        object[] terminals = route switch {
            Route.Execution => [Peer.Owned(), AttachmentPeer.Child(remote)],
            Route.Origin => [Peer.Owned(), Peer.Owned(remote), AttachmentPeer.Child(address, remote)],
            Route.Pane => [Peer.Owned(), Peer.Owned(remote)],
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
        await using var mux = await p.OpenMultiplexer(terminals, remote: true);
        var workspace = await p.Attach(mux);
        var target = mux.SessionId(address);
        var output = new TestOutput();
        var cached = mux.Attach(target, new(24, 80), output);
        var (id, args) = await p.Request("terminal.attach");
        Assert.AreEqual(route == Route.Origin ? "t8" : Peer.Studio + "/t74", args.GetProperty("terminal").GetString());
        await p.Attached(id, 7, address);
        Assert.IsTrue(await cached.Ready.WaitAsync(Limit));
        if (loss != Loss.Unplaced)
        {
            p.AdvancePoll();
            await p.ListMachines(loss == Loss.Offline ? Peer.Machine(state: "unreachable") : Peer.Machine(id: "replacement"));
            await p.Write(4, 0, "live"u8.ToArray());
            Assert.IsEmpty(await p.Expect(7, 2)); await p.Credit(4, 4);
        }
        else
        {
            int bytes = await p.WriteTerminalEvent(81, remote, "labels", new { labels = new { } });
            Assert.IsEmpty(await p.Expect(7, 2)); await p.Credit(9, bytes);
        }
        Assert.IsTrue(cached.IsEnding);
        await p.Write(7, 2, []);
        var end = await cached.Completion.WaitAsync(Limit);
        await p.Fence();
        var retry = mux.Attach(target, new(24, 80), output);
        workspace.SendInput("live"u8); CollectionAssert.AreEqual("live"u8.ToArray(), await p.Expect(4, 0));
        await p.Detach(workspace, 4);
        var expected = loss == Loss.Unplaced ? new AttachmentEnd(AttachmentEndKind.Unavailable, "Detached.")
            : new AttachmentEnd(AttachmentEndKind.Detached, null);
        Assert.AreEqual(expected, end);
        await Rejected(retry, expected.Kind);
        Assert.AreEqual(0, output.Flushes);
    }

    [TestMethod]
    public async Task SessionShutdownEndsAtTheLastGrantedDeadlineEvenWithAPendingRequest()
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), AttachmentPeer.Child()]);
        var workspace = await p.Attach(mux);
        var pending = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        await p.Request("terminal.attach");
        _ = workspace.DisposeAsync(); Assert.IsEmpty(await p.Expect(4, 2));
        p.Clock.Advance(TimeSpan.FromSeconds(1));
        var shutdown = mux.DisposeAsync();
        p.Clock.Advance(TimeSpan.FromSeconds(1)); // The pending RPC must not prolong shutdown.
        await shutdown.AsTask().WaitAsync(Limit);
        Assert.IsFalse(await pending.Ready);
        Assert.AreEqual(AttachmentEndKind.Detached, (await workspace.Completion).Kind);
    }

    [TestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true)]
    public async Task LateGrantAfterRouteLossIsClosedWithoutDisturbingWorkspace(bool timeout, bool renamedOffline)
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), AttachmentPeer.Child(remote)], remote: true);
        var workspace = await p.Attach(mux);
        var auxiliary = mux.Attach(mux.SessionId("studio/t74"), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        auxiliary.SendInput("discard"u8);
        if (timeout) p.AdvancePoll();
        else await p.TerminalEvent(81, remote, "removed", null);
        object[] machines = renamedOffline ? [Peer.Machine("office", state: "unreachable")] : [];
        await p.ListMachines(machines);
        await p.Attached(id, 7, renamedOffline ? "office/t74" : remote);
        Assert.IsEmpty(await p.Expect(7, 2)); await p.Write(7, 2, []);
        Assert.IsFalse(await auxiliary.Ready.WaitAsync(Limit));
        await p.Write(4, 0, "live"u8.ToArray()); await p.Credit(4, 4);
        await p.Detach(workspace, 4);
    }

    [TestMethod]
    public async Task FullPreGrantQueueRetiresOnlyTheBackedUpViewer()
    {
        using var p = new Peer();
        await using var mux = await p.OpenMultiplexer([Peer.Owned(), AttachmentPeer.Child()]);
        var workspace = await p.Attach(mux);
        var auxiliary = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        for (int i = 0; i < 1025; i++) auxiliary.SendInput("x"u8);
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await auxiliary.Completion.WaitAsync(Limit)).Kind);
        workspace.SendInput("live"u8); CollectionAssert.AreEqual("live"u8.ToArray(), await p.Expect(4, 0));
        await p.Attached(id, 7, "t8"); Assert.IsEmpty(await p.Expect(7, 2)); await p.Write(7, 2, []);
        await p.Detach(workspace, 4);
    }

    [TestMethod]
    public async Task LastHealthyDetachRetiresPipeWithAnUnansweredTimedOutRequest()
    {
        using var p = new Peer();
        var session = await p.OpenSnapshot([Peer.Owned(), AttachmentPeer.Child()], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var workspace = await p.Attach(mux);
        var auxiliary = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        await p.Request("terminal.attach");
        p.Clock.Advance(TimeSpan.FromSeconds(10));
        var timeout = await auxiliary.Completion.WaitAsync(Limit);
        Assert.AreEqual(AttachmentEndKind.Disconnected, timeout.Kind);
        await p.Fence(); // The healthy workspace still needs the pipe.
        await p.Detach(workspace, 4);
        Assert.AreEqual(timeout.Message, (await session.Completion.WaitAsync(Limit)).Message);
        await p.ExpectEnd();
    }

    [TestMethod]
    public async Task LateGrantAfterAttachTimeoutGetsItsOwnCloseDeadline()
    {
        using var p = new Peer();
        var session = await p.OpenSnapshot([Peer.Owned(), AttachmentPeer.Child()], docs: false);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var workspace = await p.Attach(mux);
        var auxiliary = mux.Attach(mux.SessionId("t8"), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        p.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.IsFalse(await auxiliary.Ready.WaitAsync(Limit));
        await p.Attached(id, 7, "t8"); Assert.IsEmpty(await p.Expect(7, 2));
        await p.Detach(workspace, 4);
        p.Clock.Advance(TimeSpan.FromMilliseconds(1999));
        await p.Fence(); // A late acknowledgment could still free the auxiliary slot.
        p.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var end = await session.Completion.WaitAsync(Limit);
        Assert.AreEqual(EndKind.Disconnected, end.Kind);
        StringAssert.Contains(end.Message, "Detach was not confirmed");
        await p.ExpectEnd();
    }

    static void LateCallbacks(ITerminalAttachment old)
    {
        old.SendInput("old key"u8); old.SendAutomaticReply("old reply"u8);
        old.Resize(new(10, 19)); old.Focus(false);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task DetachOrExitThenAttachAnotherTerminalOnTheSamePipe(bool exit)
    {
        using var p = new Peer(); await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        var first = new TestOutput(); var second = new TestOutput();
        var a = mux.Attach(mux.SessionId(), new(24, 80), first);
        int aId = (await p.Request("terminal.attach")).Id;
        await p.Attached(aId, auto: !exit); Assert.IsTrue(await a.Ready.WaitAsync(Limit));
        a.SendAutomaticReply("a"u8);
        CollectionAssert.AreEqual("a"u8.ToArray(), await p.Expect(4, exit ? (byte)0 : (byte)6));
        await p.Write(4, 0, [(byte)'A', 0xe2]); await p.Credit(4, 2); // unfinished UTF-8 scalar belongs to A

        await p.TerminalEvent(81, "t8", "created", Peer.Owned("t8"));
        if (exit)
        {
            await p.Write(4, 2, "{\"reason\":\"exited\",\"exit_code\":0}"u8.ToArray());
            Assert.AreEqual(AttachmentEndKind.Exited, (await a.Completion.WaitAsync(Limit)).Kind);
        }
        else await p.Detach(a, 4);
        Assert.AreEqual(ConnectionState.Connected, mux.CurrentSnapshot.Connection);
        Assert.AreEqual(exit ? 1 : 0, first.Flushes);

        var b = mux.Attach(mux.SessionId("t8"), new(32, 100), second);
        var (bId, args) = await p.Request("terminal.attach");
        Assert.AreNotEqual(aId, bId); Assert.AreEqual("t8", args.GetProperty("terminal").GetString());
        LateCallbacks(a); b.SendAutomaticReply("b"u8); // queue only B; use B's negotiated gate
        uint bChannel = exit ? 7u : 4u; // a confirmed close permits reusing the numeric channel
        await p.Attached(bId, bChannel, "t8", auto: exit); Assert.IsTrue(await b.Ready.WaitAsync(Limit));
        CollectionAssert.AreEqual("b"u8.ToArray(), await p.Expect(bChannel, exit ? (byte)6 : (byte)0));
        await a.DisposeAsync(); LateCallbacks(a); // old viewer finally shuts down while B is active
        await p.Write(bChannel, 0, "B"u8.ToArray()); await p.Credit(bChannel, 1);
        CollectionAssert.AreEqual("B"u8.ToArray(), second.Bytes);
        CollectionAssert.AreEqual(new byte[] { 65, 0xe2 }, first.Bytes);
        await p.Detach(b, bChannel); await p.Fence();
    }

    [TestMethod]
    public async Task DisposedBeforeReplySendsOnlyCloseAndHoldsSlotUntilAck()
    {
        using var p = new Peer(); await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        var a = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        LateCallbacks(a); var closing = a.DisposeAsync(); LateCallbacks(a);
        Task NoOverlap() => Rejected(mux.Attach(mux.SessionId(), new(24, 80), new TestOutput()), AttachmentEndKind.Unavailable);
        await NoOverlap(); await p.Fence(); // before the reply the client doesn't even know the channel
        await p.Attached(id); Assert.IsTrue(a.IsEnding); Assert.IsFalse(await a.Ready.WaitAsync(Limit));
        Assert.IsEmpty(await p.Expect(4, 2)); Assert.IsFalse(a.Completion.IsCompleted);
        await NoOverlap(); LateCallbacks(a); await p.Write(4, 2, []);
        await closing.AsTask().WaitAsync(Limit); Assert.AreEqual(AttachmentEndKind.Detached, (await a.Completion).Kind);
        var b = await p.Attach(mux); await p.Detach(b, 4);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task OrdinaryRefusalDiscardsOnlyThatLeasesInput(bool disposed)
    {
        using var p = new Peer(); await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        var a = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id; LateCallbacks(a);
        var close = disposed ? a.DisposeAsync().AsTask() : Task.CompletedTask;
        await p.Refuse(id, message: "private"); Assert.IsFalse(await a.Ready.WaitAsync(Limit));
        Assert.AreEqual(new AttachmentEnd(AttachmentEndKind.Unavailable, "Core refused the attachment. Select a live program."),
            await a.Completion.WaitAsync(Limit));
        await close.WaitAsync(Limit); await p.Fence();

        var b = mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        int next = (await p.Request("terminal.attach")).Id; Assert.AreNotEqual(id, next);
        LateCallbacks(a); b.Focus(true); await p.Attached(next, 7);
        Assert.IsTrue(await b.Ready.WaitAsync(Limit));
        CollectionAssert.AreEqual(new byte[]{1}, await p.Expect(7, 4));
        await p.Detach(b, 7);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task MissingReplyOrDetachAckRetiresUncertainPipe(bool accepted)
    {
        using var p = new Peer(); var session = await p.Connect();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var target = mux.SessionId();
        var lease = mux.Attach(target, new(24, 80), new TestOutput());
        int id = (await p.Request("terminal.attach")).Id;
        if (accepted) { await p.Attached(id); Assert.IsTrue(await lease.Ready.WaitAsync(Limit)); }
        var closing = lease.DisposeAsync();
        if (accepted) Assert.IsEmpty(await p.Expect(4, 2));
        // The peer never answers. Without a trusted close boundary, do not reuse the pipe.
        p.Clock.Advance(TimeSpan.FromSeconds(2));
        await closing.AsTask().WaitAsync(Limit);
        Assert.AreEqual(accepted, await lease.Ready);
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await lease.Completion).Kind);
        Assert.AreEqual(EndKind.Disconnected, (await session.Completion.WaitAsync(Limit)).Kind);
        await Rejected(mux.Attach(target, new(24, 80), new TestOutput()), AttachmentEndKind.Disconnected);
    }

    [TestMethod]
    public async Task ClosingDuringRenderWaitsForCallbackAndDropsItsLateReplyAndCredit()
    {
        using var p = new Peer(); await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        using var gate = new CallbackGate();
        ITerminalAttachment? a = null;
        bool returned = false;
        a = await p.Attach(mux, new TestOutput(_ => {
            gate.Block();
            LateCallbacks(a!); returned = true;
        }));
        await p.Write(4, 0, "paint"u8.ToArray()); await gate.Entered.WaitAsync(Limit);
        var closing = a.DisposeAsync();
        try
        {
            Assert.IsEmpty(await p.Expect(4, 2)); await p.Write(4, 2, []);
            Assert.IsFalse(a.Completion.IsCompleted);
            await Rejected(mux.Attach(mux.SessionId(), new(24, 80), new TestOutput()), AttachmentEndKind.Unavailable);
        }
        finally { gate.Release(); }
        await closing.AsTask().WaitAsync(Limit);
        Assert.AreEqual(AttachmentEndKind.Detached, (await a.Completion).Kind); Assert.IsTrue(returned);
        await p.Fence(); // no render reply, input, or credit on the closed channel
    }

    [TestMethod]
    public async Task BackedUpInputNeverCrossesTheNextAttachRequest()
    {
        using var p = new Peer(); await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.Connect());
        var a = await p.Attach(mux);
        byte[] bulk = new byte[1 << 20], old = "queued for A"u8.ToArray();
        a.SendInput(bulk); // Stop reading mid-frame while the client has a backlog for A.
        Assert.AreEqual((4u, (byte)0, bulk.Length), await p.ReadHeader());
        for (int i = 0; i < 16; i++) a.SendInput(old);
        await p.Write(4, 2, "{\"reason\":\"exited\"}"u8.ToArray());
        async Task<ITerminalAttachment> NextViewer()
        {
            Assert.AreEqual(AttachmentEndKind.Exited, (await a.Completion.WaitAsync(Limit)).Kind);
            return mux.Attach(mux.SessionId(), new(24, 80), new TestOutput());
        }
        var next = NextViewer(); await p.ReadPayload(bulk.Length);
        int id;
        for (int count = 0;; count++)
        {
            var frame = await p.ReadHeader(); var payload = await p.ReadPayload(frame.Length);
            Assert.AreEqual((byte)0, frame.Kind);
            if (frame.Channel == 0)
            {
                using var request = JsonDocument.Parse(payload);
                Assert.AreEqual("terminal.attach", request.RootElement.GetProperty("method").GetString());
                id = request.RootElement.GetProperty("id").GetInt32(); break;
            }
            // Already written frames can still be in transit, but only before the new attach.
            Assert.IsTrue(count < 16); Assert.AreEqual(4u, frame.Channel); CollectionAssert.AreEqual(old, payload);
        }
        var b = await next; await p.Attached(id, 4); Assert.IsTrue(await b.Ready.WaitAsync(Limit));
        b.SendInput("B"u8); CollectionAssert.AreEqual("B"u8.ToArray(), await p.Expect(4, 0));
        await p.Detach(b, 4);
    }

    [TestMethod]
    [DataRow("t8", 4u, "")] // A remote Backstage origin does not make a local stream relayed.
    [DataRow("studio/t74", 7u, "")]
    [DataRow("studio/t74", 4u, "{\"reason\":false}")]
    public async Task InvalidCloseStillEndsTheGateway(string address, uint channel, string payload)
    {
        using var p = new Peer();
        const string remote = "studio/t74";
        await using var mux = await p.OpenMultiplexer([Peer.Owned(remote), AttachmentPeer.Child("t8", remote)], remote: true);
        var lease = await p.Attach(mux, address: address);
        var next = mux.Observe();
        await p.Write(channel, 2, System.Text.Encoding.UTF8.GetBytes(payload));
        Assert.AreEqual(ConnectionState.Ended, (await next()).Connection);
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await lease.Completion.WaitAsync(Limit)).Kind);
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task EmptyCloseCannotAcknowledgeACloseStillQueuedBehindInput(bool remote)
    {
        using var p = new Peer();
        string address = remote ? "studio/t74" : Peer.Address;
        var session = await p.OpenSnapshot([Peer.Owned(address)], docs: false, remote: remote);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var a = await p.Attach(mux, address: address);
        byte[] bulk = new byte[1 << 20]; a.SendInput(bulk);
        Assert.AreEqual((4u, (byte)0, bulk.Length), await p.ReadHeader()); // leave the writer blocked in A's payload
        var closing = a.DisposeAsync();
        await p.Write(4, 2, []); // the peer has not received a CLOSE and has no process exit reason
        await closing.AsTask().WaitAsync(Limit);
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await a.Completion).Kind);
        if (remote)
        {
            await p.ReadPayload(bulk.Length);
            await p.Fence(); // No queued CLOSE survives the relay ending its channel.
        }
        else Assert.AreEqual(EndKind.Disconnected, (await session.Completion.WaitAsync(Limit)).Kind);
    }

    [TestMethod]
    public async Task DataOnRetiredChannelFailsClosedWithoutDeliveringToNewViewer()
    {
        using var p = new Peer(); var session = await p.Connect();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var a = await p.Attach(mux); await p.Detach(a, 4);
        var rendered = new TestOutput();
        var b = mux.Attach(mux.SessionId(), new(24, 80), rendered);
        await p.Attached((await p.Request("terminal.attach")).Id, 7); Assert.IsTrue(await b.Ready.WaitAsync(Limit));
        await p.Write(4, 0, "stale frame"u8.ToArray());
        Assert.AreEqual(AttachmentEndKind.Disconnected, (await b.Completion.WaitAsync(Limit)).Kind);
        Assert.AreEqual(EndKind.Disconnected, (await session.Completion.WaitAsync(Limit)).Kind);
        Assert.IsEmpty(rendered.Bytes); Assert.AreEqual(AttachmentEndKind.Detached, (await a.Completion).Kind);
    }
}
