using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Multiplexer.HerdrCore;

namespace Porchlight.Core.Tests;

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
        var machine = s.Directory.Machines.Single(m => !m.IsLocal);
        var create = s.CreateShellAsync(machine.Id, newSpace ? null : s.Directory.SpacesFor(machine).Single().Id,
            new(newSpace ? s.Identity.Id : machine.Id, "t74"));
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
        await Assert.ThrowsExactlyAsync<CoreException>(() => s.CreateShellAsync(machine.Id).WaitAsync(Limit));
        await Created(p, address, labels, 82);
        if (!ackFirst) { Assert.IsFalse(create.IsCompleted); await p.Reply(id, new { address }); }
        var tab = await create.WaitAsync(Limit);
        Assert.AreEqual(address, tab.Address); Assert.AreEqual(spaceId, tab.Space.Id);
        if (newSpace) Assert.AreEqual("repo", tab.Space.DisplayName);
        await p.Fence(); // No implicit attach or layout write.
    }

    [TestMethod]
    public async Task LaunchConfirmationCannotOvertakePublicationOfTheCreatedTab()
    {
        using var peer = new Peer(); await using var session = await Connect(peer);
        var adapter = new HerdrCoreMultiplexer(session);
        var launch = session.CreateShellAsync("remote-id", "sp1");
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
        var tab = await launch.WaitAsync(Limit);
        var published = adapter.ReadCatalog();
        Assert.IsNotNull(published.Snapshot.FindPlacement(HerdrCoreMultiplexer.SessionIdOf(tab.Target)));
        Assert.AreEqual("sp1", published.Directory.LocateRoot(tab.Target).Space?.Id);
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
        var local = s.Directory.Machines.Single(); var space = s.Directory.SpacesFor(local).Single(x => x.Id == "sp-empty");
        var create = s.CreateShellAsync(local.Id, space.Id, new(local.Id, "t74")); // The current pane is outside this space.
        var (id, args) = await p.Request("terminal.run");
        Assert.AreEqual(@"C:\work", args.GetProperty("cwd").GetString());
        var labels = args.GetProperty("labels"); Assert.AreEqual("sp-empty", labels.GetProperty("porchlight.space").GetString());
        await Created(p, "t75", labels); await p.Reply(id, new { address = "t75" });
        var placed = (await create.WaitAsync(Limit)).Space;
        Assert.AreEqual(space.Id, placed.Id);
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
        var create = s.CreateShellAsync(local.Id, space.Id, new(local.Id, "t74"));
        var (id, args) = await p.Request("terminal.run");
        Assert.IsFalse(args.TryGetProperty("on", out _));
        var labels = args.GetProperty("labels");
        Assert.AreEqual(spaceId, labels.GetProperty("porchlight.space").GetString());
        Assert.AreEqual(@"C:\local", args.GetProperty("cwd").GetString());
        await p.Reply(id, new { address = "t75" }); await Created(p, "t75", labels);
        Assert.AreEqual(spaceId, (await create.WaitAsync(Limit)).Space.Id);
    }

    [TestMethod]
    public async Task WrongRouteRefusalAndStaleTargetsNeverLaunchAnotherShell()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        Task Reject(Task<LiveTerminal> create) => Assert.ThrowsExactlyAsync<CoreException>(() => create.WaitAsync(Limit));
        await p.PollRemote(remote.Id, "studio", "unreachable");
        await Reject(s.CreateShellAsync(remote.Id));
        await p.PollRemote(remote.Id, "studio");
        await Reject(s.CreateShellAsync("previous-core"));
        await Reject(s.CreateShellAsync(remote.Id, "gone")); await p.Fence();
        var first = s.CreateShellAsync(remote.Id); var (id, _) = await p.Request("terminal.run");
        await Reject(s.CreateShellAsync(remote.Id)); await p.Reply(id, new { address = "t75" }); await Reject(first);
        var second = s.CreateShellAsync(remote.Id); await p.Refuse((await p.Request("terminal.run")).Id);
        await Reject(second); await p.Fence();
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task ClosingTheGatewayReleasesPendingCreation(bool acknowledged)
    {
        using var p = new Peer(); await using var s = await Connect(p);
        var create = s.CreateShellAsync(s.Directory.Machines.Single(m => !m.IsLocal).Id);
        var (id, _) = await p.Request("terminal.run");
        if (acknowledged) { await p.Reply(id, new { address = "studio/t75" }); await p.Fence(); }
        await s.DisposeAsync();
        await Assert.ThrowsExactlyAsync<CoreException>(() => create.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task ShellFinishedBeforeLaunchReplyReleasesPlacementForTheNextClick()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        var space = s.Directory.SpacesFor(remote).Single();
        var launch = s.CreateShellAsync(remote.Id, space.Id);
        var (id, args) = await p.Request("terminal.run");
        const string address = "studio/t75";
        await Created(p, address, args.GetProperty("labels"));
        byte[] finished = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq = 82, type = "finished", terminal = address } }), 10];
        await p.Write(9, 0, finished); await p.Credit(9, finished.Length);
        Assert.IsFalse(s.Terminals.Any(t => t.Address == address));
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
        var notice = await Assert.ThrowsExactlyAsync<CoreException>(() => launch);
        StringAssert.Contains(notice.Message, address);
        await p.Fence(); // Abandon selection only: no automatic retry, kill, or attach.

        var next = s.CreateShellAsync(remote.Id, space.Id); // Separate user intent on the same connection.
        var (nextId, nextArgs) = await p.Request("terminal.run"); Assert.AreNotEqual(id, nextId);
        // Even a later catalog entry for the old address cannot select it for the new click.
        await Created(p, address, args.GetProperty("labels"), 83);
        await p.Reply(nextId, new { address = "studio/t76" }); await p.Fence(); Assert.IsFalse(next.IsCompleted);
        await Created(p, "studio/t76", nextArgs.GetProperty("labels"), 84);
        Assert.AreEqual("studio/t76", (await next.WaitAsync(Limit)).Address); await p.Fence();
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
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        var launch = s.CreateShellAsync(remote.Id); var (runId, args) = await p.Request("terminal.run");
        var kill = s.KillTerminalAsync(new(s.Identity.Id, "t74")); var (killId, _) = await p.Request("terminal.kill");
        Assert.AreNotEqual(runId, killId);
        await Assert.ThrowsExactlyAsync<CoreException>(() => s.CreateShellAsync(remote.Id));
        await Assert.ThrowsExactlyAsync<CoreException>(() => s.KillTerminalAsync(new(s.Identity.Id, "t74")));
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
        await Assert.ThrowsExactlyAsync<CoreException>(() => kill.WaitAsync(Limit));
        Assert.AreEqual("studio/t75", (await launch.WaitAsync(Limit)).Address); await p.Fence();
    }

    [TestMethod]
    public async Task DisconnectReleasesBothMutations()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        var launch = s.CreateShellAsync(s.Directory.Machines.Single(m => !m.IsLocal).Id); await p.Request("terminal.run");
        var kill = s.KillTerminalAsync(new(s.Identity.Id, "t74")); await p.Request("terminal.kill");
        p.Dispose();
        await Assert.ThrowsExactlyAsync<CoreException>(() => launch.WaitAsync(Limit));
        await Assert.ThrowsExactlyAsync<CoreException>(() => kill.WaitAsync(Limit));
    }

    [TestMethod]
    [DataRow("spawn_failed", "working directory not found", true)]
    [DataRow("spawn_failed", "the holder did not answer", false)]
    [DataRow("unavailable", "registry persistence timed out; the operation may already have completed", false)]
    public async Task RetryFollowedFolderAtHomeOnlyForDefiniteSpawnFailure(string kind, string message, bool retry)
    {
        using var p = new Peer(); await using var s = await ConnectToEmptySavedSpace(p);
        var machine = s.Directory.Machines.Single(); var space = s.Directory.SpacesFor(machine).Single(x => x.Id == "sp-empty");
        var launch = s.CreateShellAsync(machine.Id, space.Id);
        var (id, args) = await p.Request("terminal.run"); Assert.AreEqual(@"C:\work", args.GetProperty("cwd").GetString());
        await p.Refuse(id, kind, message);
        if (retry)
        {
            var (retryId, retryArgs) = await p.Request("terminal.run"); Assert.AreNotEqual(id, retryId);
            Assert.AreEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), retryArgs.GetProperty("cwd").GetString());
            var labels = args.GetProperty("labels"); Assert.IsTrue(JsonElement.DeepEquals(labels, retryArgs.GetProperty("labels")));
            await p.Reply(retryId, new { address = "t75" }); await Created(p, "t75", labels);
            Assert.AreEqual("t75", (await launch.WaitAsync(Limit)).Address);
        }
        else await Assert.ThrowsExactlyAsync<CoreException>(() => launch.WaitAsync(Limit));
        await p.Fence(); // No replay on ambiguous failure, no additional launch on success.
    }

    [TestMethod]
    public async Task RetriedLaunchConfirmsTheSameMachineAcrossAliasChanges()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        const string machineId = "remote-id";

        var launch = s.CreateShellAsync(machineId, source: new(machineId, "t74"));
        var first = await p.Request("terminal.run");
        await p.PollRemote(machineId, "office");
        await p.Refuse(first.Id, "spawn_failed", "missing working directory");
        var retry = await p.Request("terminal.run");
        Assert.AreEqual(machineId, retry.Args.GetProperty("on").GetString());
        await p.PollRemote(machineId, "desk");
        await p.Reply(retry.Id, new { address = "office/t75" });
        await Created(p, "desk/t75", retry.Args.GetProperty("labels"));
        var tab = await launch.WaitAsync(Limit);
        Assert.AreEqual(new TerminalRef(machineId, "t75"), tab.Target);
        Assert.AreEqual("desk/t75", tab.Address);
    }

    [TestMethod]
    public async Task RemoteHomeRetryOmitsCwdKeepsRouteAndDoesNotRetryAgain()
    {
        using var p = new Peer(); await using var s = await Connect(p);
        var remote = s.Directory.Machines.Single(m => !m.IsLocal);
        var launch = s.CreateShellAsync(remote.Id, s.Directory.SpacesFor(remote).Single().Id, new(remote.Id, "t74"));
        var (id, args) = await p.Request("terminal.run");
        Task MissingFolder(int call) => p.Refuse(call, "spawn_failed", "missing working directory");
        await MissingFolder(id);
        var (retry, home) = await p.Request("terminal.run");
        Assert.AreEqual("/remote/repo", args.GetProperty("cwd").GetString()); Assert.IsFalse(home.TryGetProperty("cwd", out _));
        Assert.AreEqual("remote-id", home.GetProperty("on").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(args.GetProperty("labels"), home.GetProperty("labels")));
        await MissingFolder(retry);
        await Assert.ThrowsExactlyAsync<CoreException>(() => launch.WaitAsync(Limit)); await p.Fence();
    }

    [TestMethod]
    public async Task WithoutRunCapabilityCreateSendsNothing()
    {
        using var p = new Peer(); await using var s = await p.Connect();
        Assert.IsFalse(s.SupportsCreate);
        await Assert.ThrowsExactlyAsync<CoreException>(() => s.CreateShellAsync(s.Directory.Machines.Single().Id));
        await p.Fence();
    }
}
