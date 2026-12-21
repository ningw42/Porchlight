using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Multiplexer.HerdrCore.Tests;

[TestClass]
public class CreateShellTests
{
    const string Remote = "studio/t74";
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);

    static async Task<CoreSession> Connect(Peer p)
    {
        var connecting = p.Open();
        await p.Hello(run: true, kill: true, machines: true);
        await p.ListMachines(Peer.Machine(id: "remote-id"));
        await p.Reply((await p.Request("events.subscribe")).Id, new { channel = 9, seq = 80, terminals = new object[] {
            new { address = "t74", state = "live", cwd = @"C:\local", labels = new Dictionary<string, string> { ["porchlight.space"] = "local" } },
            new { address = Remote, state = "live", foreground = new { cwd = "/remote/repo" }, labels = new Dictionary<string,string> { ["porchlight.space"] = "sp1" } } } });
        return await connecting.WaitAsync(Limit);
    }

    static async Task Created(Peer p, string address, object labels, int seq = 81)
    {
        var terminal = new { state = "live", address, cwd = "/remote/repo", labels };
        byte[] line = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq, type = "created", terminal = address, data = terminal } }), 10];
        await p.Write(9, 0, line); await p.Credit(9, line.Length);
    }

    [TestMethod, DataRow(true, true), DataRow(true, false), DataRow(false, true), DataRow(false, false)]
    public async Task RemoteSpaceAndTabUseAdoptionLabelsAndWaitForTheExactCatalogEntry(bool newSpace, bool ackFirst)
    {
        using var p = new Peer(); await using var s = await Connect(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var machine = mux.CurrentSnapshot.Machines.Single(m => !m.IsLocal);
        var create = newSpace ? mux.CreateSpaceAsync(machine.Id, new("session/peer/t74"))
            : mux.CreateTabAsync(machine.Spaces.Single().Id, new("session/remote-id/t74"));
        var (id, args) = await p.Request("terminal.run");
        Assert.AreEqual("remote-id", args.GetProperty("on").GetString());
        Assert.IsTrue(args.GetProperty("keep").GetBoolean()); Assert.IsTrue(args.GetProperty("no_parent").GetBoolean());
        Assert.IsFalse(args.TryGetProperty("argv", out _) || args.TryGetProperty("line", out _));
        if (newSpace) Assert.IsFalse(args.TryGetProperty("cwd", out _)); // Current pane is on a different machine.
        else Assert.AreEqual("/remote/repo", args.GetProperty("cwd").GetString());
        var labels = args.GetProperty("labels");
        var spaceId = labels.GetProperty("porchlight.space").GetString();
        if (newSpace) StringAssert.Matches(spaceId!, new("^sp[0-9a-f]{32}$"));
        else Assert.AreEqual("sp1", spaceId);
        Assert.AreEqual(1, labels.EnumerateObject().Count());
        const string address = "studio/t75";
        if (ackFirst) await p.Reply(id, new { address });
        await Created(p, "t75", labels); // The local twin is never confirmation, in either delivery order.
        Assert.IsFalse(create.IsCompleted);
        Assert.AreEqual(new CreateResult.Failed("A shell launch is still awaiting confirmation."),
            await mux.CreateSpaceAsync(machine.Id).WaitAsync(Limit));
        await Created(p, address, labels, 82);
        if (!ackFirst) { Assert.IsFalse(create.IsCompleted); await p.Reply(id, new { address }); }
        var expected = new CreateResult.Created(new($"remote-id/{spaceId}"), new("tab/remote-id/t75"));
        Assert.AreEqual(expected, await create.WaitAsync(Limit));
        Assert.AreEqual(expected.SpaceId, mux.CurrentSnapshot.FindTab(expected.TabId)?.SpaceId);
        if (newSpace) Assert.AreEqual("repo", mux.CurrentSnapshot.FindSpace(expected.SpaceId)?.DisplayName);
        await p.Fence(); // No implicit attach or layout write.
    }

    [TestMethod]
    public async Task LaunchConfirmationCannotOvertakePublicationOfTheCreatedTab()
    {
        using var peer = new Peer(); await using var session = await Connect(peer);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(session);
        var launch = mux.CreateTabAsync(new("remote-id/sp1"));
        bool signaled = false;
        mux.SnapshotChanged += () => signaled |= mux.CurrentSnapshot.FindTab(new("tab/remote-id/t75")) != null;
        var (id, args) = await peer.Request("terminal.run");
        await Created(peer, "studio/t76", args.GetProperty("labels"));
        const string address = "studio/t75";
        // The reply continuation can run while Core consumes a batch. The shell must be
        // able to select the new tab immediately, without waiting for another event.
        var created = new { seq = 82, type = "created", terminal = address, data = Peer.Target(address, args.GetProperty("labels")) };
        var lines = Enumerable.Range(83, 128).Select(seq => JsonSerializer.Serialize(new { method = "event",
            @params = new { seq, type = "title", terminal = address, data = new { title = $"Shell {seq}" } } }));
        var events = lines.Prepend(JsonSerializer.Serialize(new { method = "event", @params = created }));
        var batch = System.Text.Encoding.UTF8.GetBytes(string.Join('\n', events) + "\n");
        await peer.Reply(id, new { address });
        await peer.Write(9, 0, batch);
        var tab = Assert.IsInstanceOfType<CreateResult.Created>(await launch.WaitAsync(Limit));
        Assert.IsTrue(signaled);
        Assert.AreEqual(new SpaceId("remote-id/sp1"), mux.CurrentSnapshot.FindTab(tab.TabId)?.SpaceId);
        await peer.Credit(9, batch.Length);
    }

    static async Task<CoreSession> ConnectToEmptySavedSpace(Peer p)
    {
        var open = p.Open();
        await p.Hello(run: true, docs: true); await p.Call("events.subscribe"); await p.Subscribe();
        var s = await open;
        await p.Reply(await p.ReadDocument(), new { version = 5, value = new { schema = 1, spaces = new[] {
            new { id = "sp-empty", folder = @"C:\work", terminals = Array.Empty<string>() } } } });
        await p.Fence(); return s;
    }

    [TestMethod]
    public async Task ATabInAnEmptySavedSpaceUsesItsFolderOnTheOwningMachine()
    {
        using var p = new Peer(); await using var s = await ConnectToEmptySavedSpace(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var create = mux.CreateTabAsync(new("peer/sp-empty"), new("session/peer/t74")); // Outside the space.
        var (id, args) = await p.Request("terminal.run");
        Assert.AreEqual(@"C:\work", args.GetProperty("cwd").GetString());
        var labels = args.GetProperty("labels"); Assert.AreEqual("sp-empty", labels.GetProperty("porchlight.space").GetString());
        await Created(p, "t75", labels); await p.Reply(id, new { address = "t75" });
        var tab = Assert.IsInstanceOfType<CreateResult.Created>(await create.WaitAsync(Limit));
        Assert.AreEqual(new SpaceId("peer/sp-empty"), tab.SpaceId);
        var placed = mux.CurrentSnapshot.FindSpace(tab.SpaceId)!;
        Assert.AreEqual("repo", placed.DisplayName); // The first live tab now names the space.
    }

    [TestMethod]
    public async Task LocalTabRequiresItsSpacesIdAndLaunchLabel()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        var local = s.Directory.Machines.Single(m => m.IsLocal);
        var space = s.Directory.SpacesFor(local).Single();
        var idContract = new NullabilityInfoContext().Create(typeof(TerminalSpace).GetProperty(nameof(TerminalSpace.Id))!);
        Assert.AreEqual(NullabilityState.NotNull, idContract.ReadState);
        var spaceId = space.Id;
        Assert.AreEqual("local", spaceId);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var create = mux.CreateTabAsync(new("peer/local"), new("session/peer/t74"));
        var (id, args) = await p.Request("terminal.run");
        Assert.IsFalse(args.TryGetProperty("on", out _));
        var labels = args.GetProperty("labels");
        Assert.AreEqual(spaceId, labels.GetProperty("porchlight.space").GetString());
        Assert.AreEqual(@"C:\local", args.GetProperty("cwd").GetString());
        await p.Reply(id, new { address = "t75" }); await Created(p, "t75", labels);
        Assert.AreEqual(new CreateResult.Created(new("peer/local"), new("tab/peer/t75")), await create.WaitAsync(Limit));
    }

    [TestMethod, DataRow(false), DataRow(true)]
    public async Task InvalidAddressTextIsASafeFailureEvenWhenProbesAreEnabled(bool probes)
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.OpenSnapshot([], docs: probes,
            run: true, save: probes, terminalGet: probes));
        if (probes) await p.ReadDocument();
        var launch = mux.CreateSpaceAsync(new("peer"));
        var (id, _) = await p.Request("terminal.run");
        // Valid JSON can still contain an unpaired surrogate that fails string decoding.
        var reply = $$"""{"jsonrpc":"2.0","id":{{id}},"result":{"address":"private-\ud800"} }""";
        await p.Write(0, 0, System.Text.Encoding.UTF8.GetBytes(reply));
        Assert.AreEqual(new CreateResult.Failed("The core returned an unexpected terminal address. Check the machine before trying again."),
            await launch.WaitAsync(Limit));
        await p.Fence();
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task MalformedSpawnErrorTextNeverAuthorizesARetry(bool malformedKind)
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await ConnectToEmptySavedSpace(p));
        var launch = mux.CreateTabAsync(new("peer/sp-empty"));
        var (id, args) = await p.Request("terminal.run");
        Assert.AreEqual(@"C:\work", args.GetProperty("cwd").GetString());
        var kind = malformedKind ? @"spawn_failed\ud800" : "spawn_failed";
        var message = malformedKind ? "missing folder" : @"private-\ud800";
        var reply = $$"""
            {"jsonrpc":"2.0","id":{{id}},"error":{"code":-32000,"message":"{{message}}","data":{"kind":"{{kind}}"} } }
            """;
        await p.Write(0, 0, System.Text.Encoding.UTF8.GetBytes(reply));
        Assert.AreEqual(new CreateResult.Failed("The core did not confirm the launch. Check the machine before trying again."),
            await launch.WaitAsync(Limit));
        await p.Fence();
    }

    [TestMethod]
    public async Task WrongRouteRefusalAndStaleTargetsNeverLaunchAnotherShell()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        MachineId remote = new("remote-id");
        var machineGone = new CreateResult.Failed("The selected machine is no longer available.");
        var spaceGone = new CreateResult.Failed("The selected space is no longer available.");
        await p.PollRemote(remote.Value, "studio", "unreachable");
        Assert.AreEqual(machineGone, await mux.CreateSpaceAsync(remote));
        await p.PollRemote(remote.Value, "studio");
        foreach (var id in new[] { "previous-core", "machine/peer", "peer\t" })
            Assert.AreEqual(machineGone, await mux.CreateSpaceAsync(new(id)));
        foreach (var id in new[] { "remote-id/gone", "foreign", "/missing", "peer/", "peer\t/work" })
            Assert.AreEqual(spaceGone, await mux.CreateTabAsync(new(id)));
        await p.Fence();
        var first = mux.CreateSpaceAsync(remote); var (id1, _) = await p.Request("terminal.run");
        Assert.IsInstanceOfType<CreateResult.Failed>(await mux.CreateSpaceAsync(remote));
        await p.Reply(id1, new { address = "t75" });
        Assert.IsInstanceOfType<CreateResult.Failed>(await first.WaitAsync(Limit));
        var second = mux.CreateSpaceAsync(remote); await p.Refuse((await p.Request("terminal.run")).Id);
        Assert.AreEqual(new CreateResult.Failed("The core did not confirm the launch. Check the machine before trying again."),
            await second.WaitAsync(Limit));
        await p.Fence();
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ClosingTheGatewayReleasesPendingCreation(bool acknowledged)
    {
        using var p = new Peer(); await using var s = await Connect(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        bool ended = false;
        mux.SnapshotChanged += () => ended |= mux.CurrentSnapshot.Connection == ConnectionState.Ended;
        var create = mux.CreateSpaceAsync(new("remote-id"));
        var (id, _) = await p.Request("terminal.run");
        if (acknowledged) { await p.Reply(id, new { address = "studio/t75" }); await p.Fence(); }
        var closing = mux.DisposeAsync().AsTask();
        Assert.AreEqual(new CreateResult.Disconnected(), await create.WaitAsync(Limit));
        Assert.IsTrue(ended);
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        Assert.AreEqual(new CreateResult.Disconnected(), await mux.CreateTabAsync(new("peer/work")));
        await closing.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task ShellFinishedBeforeLaunchReplyReleasesPlacementForTheNextClick()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        SpaceId space = new("remote-id/sp1");
        var launch = mux.CreateTabAsync(space);
        var (id, args) = await p.Request("terminal.run");
        const string address = "studio/t75";
        await Created(p, address, args.GetProperty("labels"));
        byte[] finished = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq = 82, type = "finished", terminal = address } }), 10];
        await p.Write(9, 0, finished); await p.Credit(9, finished.Length);
        Assert.IsNull(mux.CurrentSnapshot.FindTab(new("tab/remote-id/t75")));
        Assert.IsFalse(launch.IsCompleted); // No definitive launch reply yet.
        await p.Reply(id, new { address });
        await p.Fence();
        using var deadline = new CancellationTokenSource(Limit);
        while (!launch.IsCompleted)
        {
            deadline.Token.ThrowIfCancellationRequested();
            p.Clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Yield();
        }
        await p.Call("machine.list"); // Only one outstanding poll during the placement timeout.
        var notice = Assert.IsInstanceOfType<CreateResult.Failed>(await launch);
        StringAssert.Contains(notice.Message, address);
        StringAssert.Contains(notice.Message, "30 seconds");
        await p.Fence(); // Abandon selection only: no automatic retry, kill, or attach.

        var next = mux.CreateTabAsync(space); // Separate user intent on the same connection.
        var (nextId, nextArgs) = await p.Request("terminal.run"); Assert.AreNotEqual(id, nextId);
        // Even a later catalog entry for the old address cannot select it for the new click.
        await Created(p, address, args.GetProperty("labels"), 83);
        await p.Reply(nextId, new { address = "studio/t76" }); await p.Fence(); Assert.IsFalse(next.IsCompleted);
        await Created(p, "studio/t76", nextArgs.GetProperty("labels"), 84);
        Assert.AreEqual(new CreateResult.Created(space, new("tab/remote-id/t76")), await next.WaitAsync(Limit)); await p.Fence();
    }

    [TestMethod, DataRow("other-id", "remote-id"), DataRow("test", "extra")]
    public async Task AnAmbiguousRemotePrefixIsRejectedBeforeSendingAnyRoutedRequest(string otherId, string otherName)
    {
        using var p = new Peer(); var open = p.Open();
        await p.Hello(run: true, machines: true, docs: true);
        await p.ListMachines(Peer.Machine(otherName, otherId), Peer.Machine(id: "remote-id"));
        // Both another remote's alias and the gateway's own name can shadow an ID.
        var error = await Assert.ThrowsExactlyAsync<CoreException>(() => open.WaitAsync(Limit));
        StringAssert.Contains(error.Message, "Ambiguous machine directory"); await p.ExpectEnd();
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ConcurrentKillAndLaunchCompleteOnlyTheirOwnAcknowledgments(bool launchFirst)
    {
        using var p = new Peer(); await using var s = await Connect(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var launch = mux.CreateSpaceAsync(new("remote-id")); var (runId, args) = await p.Request("terminal.run");
        var kill = mux.CloseTabAsync(new("tab/peer/t74")); var (killId, _) = await p.Request("terminal.kill");
        Assert.AreNotEqual(runId, killId);
        Assert.IsInstanceOfType<CreateResult.Failed>(await mux.CreateSpaceAsync(new("remote-id")));
        Assert.IsInstanceOfType<CloseResult.Failed>(await mux.CloseTabAsync(new("tab/peer/t74")));
        await Created(p, "studio/t75", args.GetProperty("labels"));
        if (launchFirst)
        {
            await p.Reply(runId, new { address = "studio/t75" }); await launch.WaitAsync(Limit); Assert.IsFalse(kill.IsCompleted);
            await p.Refuse(killId);
        }
        else
        {
            await p.Refuse(killId); await p.Fence(); Assert.IsFalse(launch.IsCompleted);
            await p.Reply(runId, new { address = "studio/t75" });
        }
        Assert.IsInstanceOfType<CloseResult.Failed>(await kill.WaitAsync(Limit));
        Assert.AreEqual(new TabId("tab/remote-id/t75"), Assert.IsInstanceOfType<CreateResult.Created>(await launch.WaitAsync(Limit)).TabId); await p.Fence();
    }

    [TestMethod]
    public async Task DisconnectReleasesBothMutations()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var launch = mux.CreateSpaceAsync(new("remote-id")); await p.Request("terminal.run");
        var kill = mux.CloseTabAsync(new("tab/peer/t74")); await p.Request("terminal.kill");
        p.Dispose();
        Assert.AreEqual(new CreateResult.Disconnected(), await launch.WaitAsync(Limit));
        Assert.AreEqual(ConnectionState.Ended, mux.CurrentSnapshot.Connection);
        Assert.AreEqual(new CloseResult.Disconnected(), await kill.WaitAsync(Limit));
    }

    [TestMethod]
    [DataRow("spawn_failed", "working directory not found", true)]
    [DataRow("spawn_failed", "the holder did not answer", false)]
    [DataRow("unavailable", "registry persistence timed out; the operation may already have completed", false)]
    public async Task RetryFollowedFolderAtHomeOnlyForDefiniteSpawnFailure(string kind, string message, bool retry)
    {
        using var p = new Peer(); await using var s = await ConnectToEmptySavedSpace(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var launch = mux.CreateTabAsync(new("peer/sp-empty"));
        var (id, args) = await p.Request("terminal.run"); Assert.AreEqual(@"C:\work", args.GetProperty("cwd").GetString());
        await p.Refuse(id, kind, message);
        if (retry)
        {
            var (retryId, retryArgs) = await p.Request("terminal.run"); Assert.AreNotEqual(id, retryId);
            Assert.AreEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), retryArgs.GetProperty("cwd").GetString());
            var labels = args.GetProperty("labels"); Assert.IsTrue(JsonElement.DeepEquals(labels, retryArgs.GetProperty("labels")));
            await p.Reply(retryId, new { address = "t75" }); await Created(p, "t75", labels);
            Assert.AreEqual(new CreateResult.Created(new("peer/sp-empty"), new("tab/peer/t75")), await launch.WaitAsync(Limit));
        }
        else Assert.IsInstanceOfType<CreateResult.Failed>(await launch.WaitAsync(Limit));
        await p.Fence(); // No replay on ambiguous failure, no additional launch on success.
    }

    [TestMethod]
    public async Task RetriedLaunchConfirmsTheSameMachineAcrossAliasChanges()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        const string machineId = "remote-id";

        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var launch = mux.CreateSpaceAsync(new(machineId), new("session/remote-id/t74"));
        var first = await p.Request("terminal.run");
        await p.PollRemote(machineId, "office");
        await p.Refuse(first.Id, "spawn_failed", "missing working directory");
        var retry = await p.Request("terminal.run");
        Assert.AreEqual(machineId, retry.Args.GetProperty("on").GetString());
        await p.PollRemote(machineId, "desk");
        await p.Reply(retry.Id, new { address = "office/t75" });
        await Created(p, "desk/t75", retry.Args.GetProperty("labels"));
        var tab = Assert.IsInstanceOfType<CreateResult.Created>(await launch.WaitAsync(Limit));
        Assert.AreEqual(new TabId("tab/remote-id/t75"), tab.TabId);
        Assert.AreEqual("desk/t75", mux.CurrentSnapshot.FindPlacement(new("session/remote-id/t75"))?.Session.DisplayLocator);
    }

    [TestMethod]
    public async Task RemoteHomeRetryOmitsCwdKeepsRouteAndDoesNotRetryAgain()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        mux.SetLaunchDisplay(new(new(1, 2, 3), new(30, 30, 46), new(245, 224, 220)));
        var launch = mux.CreateTabAsync(new("remote-id/sp1"), new("session/remote-id/t74"));
        var (id, args) = await p.Request("terminal.run");
        var display = args.GetProperty("display");
        Assert.AreEqual("#1e1e2e", display.GetProperty("bg").GetString());
        mux.SetLaunchDisplay(new(default, new(255, 255, 255), default));
        Task MissingFolder(int call) => p.Refuse(call, "spawn_failed", "missing working directory");
        await MissingFolder(id);
        var (retry, home) = await p.Request("terminal.run");
        Assert.AreEqual("/remote/repo", args.GetProperty("cwd").GetString()); Assert.IsFalse(home.TryGetProperty("cwd", out _));
        Assert.AreEqual("remote-id", home.GetProperty("on").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(args.GetProperty("labels"), home.GetProperty("labels")));
        Assert.IsTrue(JsonElement.DeepEquals(display, home.GetProperty("display")));
        await MissingFolder(retry);
        Assert.IsInstanceOfType<CreateResult.Failed>(await launch.WaitAsync(Limit));
        var next = mux.CreateSpaceAsync(new("remote-id"));
        var request = await p.Request("terminal.run");
        Assert.AreEqual("#ffffff", request.Args.GetProperty("display").GetProperty("bg").GetString());
        await p.Refuse(request.Id);
        Assert.IsInstanceOfType<CreateResult.Failed>(await next.WaitAsync(Limit));
        await p.Fence();
    }

    [TestMethod]
    public async Task DefaultTargetsAndExplicitDefaultHintsThrowBeforeReturningATask()
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await Connect(p));
        Assert.ThrowsExactly<ArgumentException>(() => { _ = mux.CreateSpaceAsync(default); });
        Assert.ThrowsExactly<ArgumentException>(() => { _ = mux.CreateTabAsync(default); });
        Assert.ThrowsExactly<ArgumentException>(() => { _ = mux.CreateSpaceAsync(new("peer"), default(TerminalSessionId)); });
        Assert.ThrowsExactly<ArgumentException>(() => { _ = mux.CreateTabAsync(new("peer/local"), default(TerminalSessionId)); });
        await p.Fence();
    }

    [TestMethod, DataRow("foreign"), DataRow("session/peer/t99"), DataRow("session/peer/t2")]
    public async Task UnusableHintsAreIgnoredAndEmbeddedSpaceSlashesSurvive(string hint)
    {
        using var p = new Peer();
        var labels = new Dictionary<string, string> { ["porchlight.space"] = "work/plan" };
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.OpenSnapshot([
            Peer.Target("t1", labels), new { address = "t2", state = "live", parent = "t1", cwd = @"C:\private" }
        ], docs: false, run: true));
        var launch = mux.CreateTabAsync(new("peer/work/plan"), new(hint));
        var (id, args) = await p.Request("terminal.run");
        Assert.AreEqual("work/plan", args.GetProperty("labels").GetProperty("porchlight.space").GetString());
        Assert.AreEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), args.GetProperty("cwd").GetString());
        await p.Reply(id, new { address = "t3" }); await Created(p, "t3", labels);
        Assert.AreEqual(new CreateResult.Created(new("peer/work/plan"), new("tab/peer/t3")), await launch.WaitAsync(Limit));
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task StoppingPrecedesCapabilityAndTargetChecksAndWaitsForEndedSignal(bool supportsRun)
    {
        using var p = new Peer();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(await p.OpenSnapshot([Peer.Owned()], docs: false, run: supportsRun));
        await p.Attach(mux);
        using var signal = new CallbackGate();
        mux.SnapshotChanged += () => { if (mux.CurrentSnapshot.Connection == ConnectionState.Ended) signal.Block(); };
        var disposing = mux.DisposeAsync().AsTask();
        await p.Expect(4, 2);
        var space = mux.CreateSpaceAsync(new("invalid/machine"));
        var tab = mux.CreateTabAsync(new("invalid-space"));
        try
        {
            await p.Write(4, 2, []);
            await signal.Entered.WaitAsync(Limit);
            Assert.IsFalse(space.IsCompleted);
            Assert.IsFalse(tab.IsCompleted);
        }
        finally { signal.Release(); }
        Assert.AreEqual(new CreateResult.Disconnected(), await space.WaitAsync(Limit));
        Assert.AreEqual(new CreateResult.Disconnected(), await tab.WaitAsync(Limit));
        await disposing.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task WithoutRunCapabilityCreateSendsNothing()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        await using IMultiplexer mux = new HerdrCoreMultiplexer(s);
        var rejected = new CreateResult.Failed("This core does not support terminal.run.");
        Assert.AreEqual(rejected, await mux.CreateSpaceAsync(new("invalid/machine")));
        Assert.AreEqual(rejected, await mux.CreateTabAsync(new("invalid-space")));
        await p.Fence();
    }
}
