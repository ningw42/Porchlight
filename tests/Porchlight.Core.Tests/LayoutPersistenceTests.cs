using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class LayoutPersistenceTests
{
    const string Work = "sp1", Studio = "core-studio";
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);
    static readonly object Unwritten = new { version = 0, value = (object?)null };

    static readonly object Labels = new Dictionary<string, string> { ["porchlight.space"] = Work };
    static object Terminal(string address, string name, object? labels = null) => new { address, state = "live", name,
        title = name, status = new { app = "porchlight-fixture" }, labels = labels ?? new { } };

    static object Layout(params string[] terminals) => new { schema = 1, spaces = new[] { new { id = Work, folder = "/work", terminals } } };

    static async Task<CoreSession> Connect(Peer p, object[] terminals, bool remote = false, bool docs = true, bool save = true)
    {
        var opening = p.Open();
        await p.Hello(run: true, docs: docs, save: save, machines: remote);
        if (remote) await p.Reply((await p.Request("machine.list")).Id,
            new { machines = new[] { new { id = Studio, name = "studio", state = "connected" } } });
        await p.Reply((await p.Request("events.subscribe")).Id, new { channel = 9, seq = 80, terminals });
        return await opening.WaitAsync(Limit);
    }

    static void CheckDocument(JsonElement args, string? on)
    {
        Assert.AreEqual("porchlight", args.GetProperty("name").GetString());
        if (on == null) Assert.IsFalse(args.TryGetProperty("on", out _));
        else Assert.AreEqual(on, args.GetProperty("on").GetString());
    }

    static async Task<int> Read(Peer p, string? on = null)
    {
        var (id, args) = await p.Request("doc.get"); CheckDocument(args, on); return id;
    }

    static async Task<(int Id, JsonElement Value)> Save(Peer p, int version, string? on = null, int? eventBytes = null)
    {
        // A catalog event that starts a save earns credit independently of the control RPC.
        var frame = await p.ReadHeader();
        if (eventBytes is int bytes && frame.Channel == 9)
        {
            Assert.AreEqual((byte)1, frame.Kind); Assert.AreEqual(4, frame.Length);
            Assert.AreEqual(bytes, BinaryPrimitives.ReadInt32LittleEndian(await p.ReadPayload(frame.Length)));
            eventBytes = null; frame = await p.ReadHeader();
        }
        Assert.AreEqual(0u, frame.Channel); Assert.AreEqual((byte)0, frame.Kind);
        using var doc = JsonDocument.Parse(await p.ReadPayload(frame.Length));
        var rpc = doc.RootElement; Assert.AreEqual("doc.set", rpc.GetProperty("method").GetString());
        var args = rpc.GetProperty("params"); CheckDocument(args, on);
        Assert.AreEqual(version, args.GetProperty("version").GetInt32());
        Assert.AreEqual(on == null ? 3 : 4, args.EnumerateObject().Count());
        if (eventBytes is int remaining) await p.Credit(9, remaining);
        return (rpc.GetProperty("id").GetInt32(), args.GetProperty("value").Clone());
    }

    static void AssertSaved(JsonElement value, params string[] expected)
    {
        Assert.AreEqual(1, value.GetProperty("schema").GetInt32());
        var space = value.GetProperty("spaces").EnumerateArray().Single();
        Assert.AreEqual(Work, space.GetProperty("id").GetString());
        CollectionAssert.AreEqual(expected, space.GetProperty("terminals").EnumerateArray().Select(t => t.GetString()).ToArray());
    }

    static void AssertShown(CoreSession session, Machine machine, params string[] expected) => CollectionAssert.AreEqual(expected,
        session.Directory.TerminalsIn(machine, new(Work, "Work")).Select(t => t.Title).ToArray());

    static async Task<int> Created(Peer p, int seq, string address, object terminal)
    {
        byte[] line = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new {
            seq, type = "created", terminal = address, data = terminal } }), 10];
        await p.Write(9, 0, line); return line.Length;
    }

    static async Task Closed(Peer p, CoreSession s)
    {
        await s.DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.AreEqual(EndKind.Detached, (await s.Completion.WaitAsync(Limit)).Kind);
        await p.ExpectEnd(); // Also rejects an unexpected request sent during shutdown.
    }

    [TestMethod, DataRow(2L), DataRow(0L), DataRow(-1L), DataRow(4294967297L)]
    public async Task UnsupportedSchemaFencesOnlyItsMachineUntilAValidRead(long schema)
    {
        using var p = new Peer();
        var s = await Connect(p, [Terminal("t1", "Local", Labels), Terminal("studio/t1", "Remote", Labels)], remote: true);
        int local = await Read(p), remote = await Read(p, Studio);
        await p.Reply(remote, new { version = 8, value = new { schema, spaces = new[] {
            new { id = "future", folder = "/future", terminals = new[] { "t1" } } } } });
        await p.Fence();
        Assert.AreEqual("studio: space layout uses an unsupported version. Update Porchlight to save changes.", s.Directory.LayoutWarning);
        var studio = s.Directory.Machines.Single(m => !m.IsLocal);
        Assert.AreEqual(Work, s.Directory.SpacesFor(studio).Single().Id);
        AssertShown(s, studio, "Remote");
        await p.Reply(local, Unwritten);
        var save = await Save(p, 0);
        await p.Reply(save.Id, new { version = 1 }); await p.Fence();
        await p.Credit(9, await Created(p, 81, "studio/t2", Terminal("studio/t2", "Later", Labels)));
        await p.Fence(); AssertShown(s, studio, "Remote", "Later");
        await p.Reply(await ChangedDocument(p, 82, "studio"), new { version = 9, value = new { schema = 1, spaces = Array.Empty<object>() } });
        var recovered = await Save(p, 9, Studio);
        AssertSaved(recovered.Value, "t1", "t2");
        await p.Reply(recovered.Id, new { version = 10 }); await p.Fence();
        Assert.IsNull(s.Directory.LayoutWarning);
        await Closed(p, s);
    }

    [TestMethod]
    public async Task SimultaneousFailuresShowEachMachinesWarningUntilItRecovers()
    {
        using var p = new Peer();
        var s = await Connect(p, [], remote: true);
        int local = await Read(p), remote = await Read(p, Studio);
        await p.Refuse(local);
        await p.Reply(remote, new { version = 4, value = new { schema = 2 } });
        await p.Fence();
        const string update = "studio: space layout uses an unsupported version. Update Porchlight to save changes.";
        Assert.AreEqual($"Local: tab order can't be saved.{Environment.NewLine}{update}", s.Directory.LayoutWarning);
        await p.Reply(await ChangedDocument(p, 81), Unwritten); await p.Fence();
        Assert.AreEqual(update, s.Directory.LayoutWarning);
        await p.Reply(await ChangedDocument(p, 82, "studio"), Unwritten); await p.Fence();
        Assert.IsNull(s.Directory.LayoutWarning);
        await Closed(p, s);
    }

    [TestMethod]
    public async Task LaunchAppendsImmediatelyAndReconnectSavesWhatCloseDidNotWaitFor()
    {
        object[] snapshot = [Terminal("t4", "Shell"), Terminal("t8", "Logs", Labels), Terminal("t7", "Editor")];
        using var p = new Peer(); var s = await Connect(p, snapshot); var local = s.Directory.Machines.Single();
        await p.Reply(await Read(p), new { version = 1, value = Layout("t7", "t4") });
        var first = await Save(p, 1);
        AssertSaved(first.Value, "t7", "t4", "t8");
        await p.Fence(); AssertShown(s, local, "Editor", "Shell", "Logs");

        var launch = s.CreateShellAsync(local, s.Directory.SpacesFor(local).Single(), "t7");
        var (run, args) = await p.Request("terminal.run"); var labels = args.GetProperty("labels");
        Assert.AreEqual(Work, labels.GetProperty("porchlight.space").GetString());
        var born = Terminal("t1", "New", labels); // Lexically before Logs, but created after it.
        await p.Reply(run, new { address = "t1" }); await p.Credit(9, await Created(p, 81, "t1", born));
        Assert.AreEqual("t1", (await launch.WaitAsync(Limit)).Address);
        AssertShown(s, local, "Editor", "Shell", "Logs", "New");
        await p.Fence(); // No second doc.set or implicit attach while the first write is unacknowledged.

        // The peer has received Logs but has not acknowledged it. Closing does not send or wait for New.
        await Closed(p, s);
        using var again = new Peer(); var reopened = await Connect(again, [born, ..snapshot]);
        await again.Reply(await Read(again), new { version = 2, value = first.Value });
        var latest = await Save(again, 2);
        AssertSaved(latest.Value, "t7", "t4", "t8", "t1");
        await again.Reply(latest.Id, new { version = 3 }); await again.Fence();
        AssertShown(reopened, reopened.Directory.Machines.Single(), "Editor", "Shell", "Logs", "New");
        await Closed(again, reopened);
    }

    [TestMethod]
    public async Task CloseDoesNotWaitForInitialRead()
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Logs", Labels)]);
        await Read(p); await Closed(p, s); // No reply or write needed to close.
    }

    [TestMethod]
    public async Task NewerDocumentWithPendingAppendsPreservesUnknownRootAndSpaceProperties()
    {
        var original = JsonSerializer.Deserialize<JsonElement>("""
            {"schema":1,"extra":{"from":"another client"},"spaces":[{"id":"sp1","folder":"/original",
              "custom":7,"future":[true,null,{"nested":42}],"terminals":["t3"]}]}
            """);
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Logs", Labels)]);
        await p.Reply(await Read(p), new { version = 3, value = original });
        var first = await Save(p, 3);
        var echo = "{\"method\":\"event\",\"params\":{\"seq\":81,\"type\":\"doc\",\"data\":{\"name\":\"porchlight\",\"version\":4}}}\n"u8.ToArray();
        await p.Write(9, 0, echo); await p.Credit(9, echo.Length);
        await p.Credit(9, await Created(p, 82, "t1", Terminal("t1", "New", Labels)));
        await p.Reply(first.Id, new { version = 4 });
        var other = JsonNode.Parse(first.Value.GetRawText())!;
        other["spaces"]![0]!["custom"] = 9; // Newer than our ack; only Logs has a saved position so far.
        await p.Reply(await Read(p), new { version = 5, value = other });
        var last = await Save(p, 5);
        AssertSaved(last.Value, "t3", "t8", "t1");
        var space = last.Value.GetProperty("spaces")[0];
        Assert.AreEqual("/original", space.GetProperty("folder").GetString());
        Assert.AreEqual(9, space.GetProperty("custom").GetInt32());
        Assert.IsTrue(JsonElement.DeepEquals(original.GetProperty("extra"), last.Value.GetProperty("extra")));
        Assert.IsTrue(JsonElement.DeepEquals(original.GetProperty("spaces")[0].GetProperty("future"), space.GetProperty("future")));
        await p.Reply(last.Id, new { version = 6 }); await p.Fence();
        AssertShown(s, s.Directory.Machines.Single(), "Logs", "New");
        await Closed(p, s);
    }

    [TestMethod]
    [DataRow("refused")] // RPC error, distinct from result: null.
    [DataRow("null")]
    [DataRow("""{"version":0}""")]
    [DataRow("""{"value":null}""")]
    [DataRow("""{"version":"0","value":null}""")]
    [DataRow("""{"version":-1,"value":null}""")]
    [DataRow("""{"version":1,"value":null}""")]
    [DataRow("""{"version":1,"value":[]}""")]
    [DataRow("""{"version":1,"value":{"spaces":[]}}""")]
    [DataRow("""{"version":1,"value":{"schema":"2","spaces":[]}}""")]
    [DataRow("""{"version":1,"value":{"schema":2.5,"spaces":[]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"schema":1,"spaces":[]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":{}}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[null]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","folder":"","terminals":[]},{"id":"s","folder":"","terminals":[]}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":" ","folder":"","terminals":[]}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"bad\nid","folder":"","terminals":[]}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","terminals":[]}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","folder":42,"terminals":[]}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","folder":""}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","folder":"","terminals":{}}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","folder":"","terminals":[23]}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","folder":"","terminals":["t01"]}]}}""")]
    [DataRow("""{"version":1,"value":{"schema":1,"spaces":[{"id":"s","folder":"","terminals":["studio/t1"]}]}}""")]
    public async Task RefusedOrUndecodableReadNeverAuthorizesAWrite(string result)
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Logs", Labels)]);
        int read = await Read(p);
        if (result == "refused") await p.Refuse(read); else await p.Reply(read, JsonSerializer.Deserialize<JsonElement>(result));
        await p.Fence(); Assert.AreEqual("Local: tab order can't be saved.", s.Directory.LayoutWarning);
        await p.Credit(9, await Created(p, 81, "t1", Terminal("t1", "New", Labels)));
        await p.Fence(); await Closed(p, s);
    }

    [TestMethod, DataRow(true, false), DataRow(false, true)]
    public async Task SavingRequiresBothDocumentMethods(bool docs, bool save)
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Logs", Labels)], docs: docs, save: save);
        if (docs) await p.Reply(await Read(p), Unwritten);
        await p.Fence(); Assert.IsNull(s.Directory.LayoutWarning); await Closed(p, s);
    }

    [TestMethod]
    public async Task ConflictRereadsAndAppendsToWinningOrderAndLaterClicksStillSave()
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Logs", Labels), Terminal("t7", "Editor"), Terminal("t4", "Shell")]);
        var local = s.Directory.Machines.Single();
        await p.Reply(await Read(p), new { version = 1, value = Layout("t7", "t4") });
        var first = await Save(p, 1);
        await p.Write(0, 0, JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = first.Id,
            error = new { code = -32000, message = "document changed", data = new { kind = "conflict" } } }));
        var winner = Layout("t4", "t7");
        await p.Reply(await Read(p), new { version = 2, value = winner });
        var retry = await Save(p, 2); AssertSaved(retry.Value, "t4", "t7", "t8");
        await p.Reply(retry.Id, new { version = 3 }); await p.Fence();
        AssertShown(s, local, "Shell", "Editor", "Logs"); Assert.IsNull(s.Directory.LayoutWarning);

        var launch = s.CreateShellAsync(local, s.Directory.SpacesFor(local).Single());
        var (run, args) = await p.Request("terminal.run"); var labels = args.GetProperty("labels");
        await p.Reply(run, new { address = "t1" });
        var save = await Save(p, 3, eventBytes: await Created(p, 81, "t1", Terminal("t1", "New", labels)));
        AssertSaved(save.Value, "t4", "t7", "t8", "t1");
        Assert.AreEqual("t1", (await launch.WaitAsync(Limit)).Address);
        await p.Reply(save.Id, new { version = 4 }); await p.Fence(); await Closed(p, s);
    }

    [TestMethod]
    public async Task MissingVersionBlocksAppendsUntilAValidRefresh()
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t4", "Shell"), Terminal("t7", "Editor"), Terminal("t8", "Logs", Labels)]);
        await p.Reply(await Read(p), new { value = Layout("t7", "t4") }); await p.Fence();
        AssertShown(s, s.Directory.Machines.Single(), "Editor", "Shell", "Logs");
        Assert.AreEqual("Local: tab order can't be saved.", s.Directory.LayoutWarning);
        var refresh = await ChangedDocument(p, 81);
        await p.Reply(refresh, new { version = 2, value = Layout("t7", "t4") });
        var save = await Save(p, 2); AssertSaved(save.Value, "t7", "t4", "t8");
        await p.Reply(save.Id, new { version = 3 }); await p.Fence(); Assert.IsNull(s.Directory.LayoutWarning); await Closed(p, s);
    }

    static async Task<int> ChangedDocument(Peer p, int seq, string? machine = null)
    {
        byte[] line = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq, type = "doc", machine, data = new { name = "porchlight" } } }), 10];
        await p.Write(9, 0, line); int read = await Read(p, machine == null ? null : Studio); await p.Credit(9, line.Length); return read;
    }

    [TestMethod]
    public async Task RefusedSaveWarnsUntilAFreshReadEnablesSavingAgain()
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Logs", Labels)]);
        var otherFields = new { schema = 1, spaces = Array.Empty<object>(), future = new { key = "preserved" } };
        await p.Reply(await Read(p), new { version = 1, value = otherFields });
        var refused = await Save(p, 1); await p.Refuse(refused.Id); await p.Fence();
        Assert.AreEqual("Local: tab order can't be saved.", s.Directory.LayoutWarning);
        await p.Credit(9, await Created(p, 81, "t1", Terminal("t1", "New", Labels))); await p.Fence();
        AssertShown(s, s.Directory.Machines.Single(), "Logs", "New");
        await p.Reply(await ChangedDocument(p, 82), new { version = 2, value = otherFields });
        var recovered = await Save(p, 2); AssertSaved(recovered.Value, "t8", "t1");
        Assert.AreEqual("preserved", recovered.Value.GetProperty("future").GetProperty("key").GetString());
        await p.Reply(recovered.Id, new { version = 3 }); await p.Fence(); Assert.IsNull(s.Directory.LayoutWarning); await Closed(p, s);
    }

    [TestMethod, DataRow(true), DataRow(false)]
    public async Task SnapshotUsesCoreIdOrderAndPersistsUnnamedSpaceWithFirstMembersFolder(bool withFolder)
    {
        var first = new { address = "t9", state = "live", labels = Labels, foreground = new { cwd = withFolder ? "/work/lead" : null } };
        using var p = new Peer(); var s = await Connect(p, [Terminal("t10", "Later", Labels), first]);
        var machine = s.Directory.Machines.Single(); var space = s.Directory.SpacesFor(machine).Single();
        Assert.AreEqual(withFolder ? "lead" : "~", space.DisplayName);
        CollectionAssert.AreEqual(new[] { "t9", "t10" }, s.Directory.TerminalsIn(machine, space).Select(t => t.Address).ToArray());
        await p.Reply(await Read(p), Unwritten);
        var save = await Save(p, 0); var saved = save.Value.GetProperty("spaces")[0];
        CollectionAssert.AreEquivalent(new[] { "schema", "spaces" }, save.Value.EnumerateObject().Select(p => p.Name).ToArray());
        CollectionAssert.AreEquivalent(new[] { "id", "folder", "terminals" }, saved.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.AreEqual(withFolder ? "/work/lead" : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), saved.GetProperty("folder").GetString());
        AssertSaved(save.Value, "t9", "t10");
        await p.Reply(save.Id, new { version = 1 }); await p.Fence(); Assert.AreEqual(space.DisplayName, s.Directory.SpacesFor(machine).Single().DisplayName);
        await Closed(p, s);
    }

    [TestMethod]
    public async Task UnassignedTerminalsAndNewUnassignedShellNeverCreateALayout()
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Outside", new Dictionary<string, string> { ["herdr.space"] = Work })]);
        var local = s.Directory.Machines.Single(); await p.Reply(await Read(p), Unwritten); await p.Fence();
        var launch = s.CreateShellAsync(local, TerminalSpace.Unassigned);
        var (id, args) = await p.Request("terminal.run"); Assert.IsFalse(args.TryGetProperty("labels", out _));
        await p.Reply(id, new { address = "t1" }); await p.Credit(9, await Created(p, 81, "t1", Terminal("t1", "New")));
        Assert.AreEqual(TerminalSpace.Unassigned, (await launch.WaitAsync(Limit)).Space);
        Assert.AreEqual(TerminalSpace.Unassigned, s.Directory.SpacesFor(local).Single());
        CollectionAssert.AreEqual(new[] { "t8", "t1" }, s.Directory.TerminalsIn(local, TerminalSpace.Unassigned).Select(t => t.Address).ToArray());
        await p.Fence(); await Closed(p, s);
    }

    [TestMethod]
    public async Task RemoteAdoptionPinsStableMachineIdButStoresMachineLocalAddresses()
    {
        using var p = new Peer(); var s = await Connect(p, [Terminal("t8", "Local twin"), Terminal("studio/t9", "Outside")], remote: true);
        int local = await Read(p), remote = await Read(p, Studio);
        await p.Reply(local, Unwritten); await p.Reply(remote, Unwritten); await p.Fence();
        int bytes = await Created(p, 81, "studio/t8", Terminal("studio/t8", "Logs", Labels));
        var save = await Save(p, 0, Studio, bytes);
        AssertSaved(save.Value, "t8");
        await p.Reply(save.Id, new { version = 1 }); await p.Fence();
        AssertShown(s, s.Directory.Machines.Single(m => !m.IsLocal), "Logs");
        Assert.AreEqual(TerminalSpace.Unassigned, s.Terminals.Single(t => t.Address == "t8").Space);
        await Closed(p, s);
    }
}
