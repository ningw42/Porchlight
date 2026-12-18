using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

// Independent wire oracle: a single private random pipe, no CLI, no core, no child processes.
sealed class Peer : IDisposable
{
    internal const string Address = "t74", Studio = "core-studio";
    internal static object Target(string id = Address, object? labels = null) => new { address = id, state = "live", name = "fixture", labels };
    internal static readonly object Labels = new Dictionary<string, string> { ["porchlight.space"] = "work" };
    internal static object Owned(string id = Address) => Target(id, Labels);
    readonly NamedPipeServerStream pipe;
    readonly CancellationTokenSource deadline;
    readonly string pipeName;
    internal string PipePath { get; }
    internal Peer(int timeoutSeconds = 10)
    {
        deadline = new(TimeSpan.FromSeconds(timeoutSeconds));
        pipeName = "porchlight-test-" + Guid.NewGuid().ToString("N");
        PipePath = CoreEndpoint.Prefix + pipeName;
        // Let a complete CLOSE ack reach the pipe while the client reader is blocked in
        // render. A zero output quota can make the fake peer wait for that very reader.
        pipe = new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: 4096, outBufferSize: 4096);
    }
    internal async Task ReadHelloRequestAsync()
    {
        await pipe.WaitForConnectionAsync(deadline.Token);
        using var line = new MemoryStream(); byte[] one = [0];
        do { await pipe.ReadExactlyAsync(one, deadline.Token); if (one[0] != 10) line.WriteByte(one[0]); } while (one[0] != 10);
        var msg = JsonDocument.Parse(line.ToArray()).RootElement;
        Assert.AreEqual("hello", msg.GetProperty("method").GetString()); Assert.IsTrue(msg.GetProperty("params").GetProperty("framed").GetBoolean());
    }
    internal async Task Hello(bool auto = true, int generation = 1, bool machines = false, bool docs = false, bool exec = false, bool kill = false, bool run = false, bool save = false, bool label = false, bool terminalGet = false)
    {
        await ReadHelloRequestAsync();
        var methods = new List<string> { "events.subscribe", "terminal.attach" };
        if (machines) methods.Add("machine.list");
        if (docs) methods.Add("doc.get");
        if (save) methods.Add("doc.set");
        if (terminalGet) methods.Add("terminal.get");
        if (exec) methods.Add("machine.exec");
        if (kill) methods.Add("terminal.kill");
        if (run) methods.Add("terminal.run");
        if (label) methods.Add("terminal.label");
        await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc="2.0", id=1, result=new { core=new { id="peer", name="test" },
            version="test", generation, framed=true, methods, features=auto ? new[]{"automatic_input"} : [] } }), deadline.Token);
        await pipe.WriteAsync("\n"u8.ToArray(), deadline.Token);
    }
    internal async Task<(uint Channel, byte Kind, int Length)> ReadHeader()
    {
        byte[] h = new byte[9]; await pipe.ReadExactlyAsync(h, deadline.Token);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(5)); Assert.IsTrue(n <= 16 << 20);
        return (BinaryPrimitives.ReadUInt32LittleEndian(h), h[4], (int)n);
    }
    internal async Task<byte[]> ReadPayload(int length)
    {
        byte[] b = new byte[length]; await pipe.ReadExactlyAsync(b, deadline.Token); return b;
    }
    internal async Task<byte[]> Expect(uint ch, byte kind)
    {
        var frame = await ReadHeader(); Assert.AreEqual(ch,frame.Channel); Assert.AreEqual(kind,frame.Kind);
        return await ReadPayload(frame.Length);
    }
    internal async Task ExpectEnd()
    {
        try { Assert.AreEqual(0,await pipe.ReadAsync(new byte[1],deadline.Token)); }
        catch (IOException) { } // A broken pipe also signals the client closed its end.
    }
    internal async Task<(int Id, JsonElement Args)> Request(string method)
    {
        using var doc = JsonDocument.Parse(await Expect(0,0));
        var value = doc.RootElement;
        Assert.AreEqual(method,value.GetProperty("method").GetString());
        return (value.GetProperty("id").GetInt32(), value.GetProperty("params").Clone());
    }
    internal async Task<JsonElement> Call(string method) => (await Request(method)).Args;
    internal async Task Write(uint ch, byte kind, byte[] b, int? declaredLength = null)
    {
        byte[] h = new byte[9]; BinaryPrimitives.WriteUInt32LittleEndian(h,ch); h[4]=kind;
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(5),declaredLength ?? b.Length);
        await pipe.WriteAsync(h.AsMemory(0,3), deadline.Token); await pipe.WriteAsync(h.AsMemory(3), deadline.Token);
        await pipe.WriteAsync(b, deadline.Token);
    }
    internal Task Reply(int id, object result) => Write(0,0,JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc="2.0",id,result }));
    internal Task Subscribe() => Reply(2,new {channel=9, seq=80, terminals=new[]{Owned(),Owned("other/t10")} });
    internal Task Attached(int id, uint channel=4, string address=Address, bool auto=true) =>
        Reply(id,new { channel, terminal=Target(address), automatic_input=auto });
    internal Task Refuse(int id, string? kind = null, string message = "Target no longer available")
    {
        const int code = -32000;
        object error = kind == null ? new { code, message } : new { code, message, data = new { kind } };
        return Write(0, 0, JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, error }));
    }
    internal async Task Credit(uint ch,int len) => Assert.AreEqual(len,BinaryPrimitives.ReadInt32LittleEndian(await Expect(ch,1)));
    internal async Task<Stream> OpenStreamAsync(CancellationToken token = default)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync(2000, token).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
    internal FakeTimeProvider Clock { get; } = new();
    internal static object Machine(string name = "studio", string id = Studio, string state = "connected") => new { id, name, state };
    internal Task ReplyMachines(params object[] machines) => Reply(4, new { machines });
    internal async Task ListMachines(params object[] machines)
    {
        await Call("machine.list");
        await ReplyMachines(machines);
    }

    internal void AdvancePoll() => Clock.Advance(TimeSpan.FromSeconds(10));
    internal async Task<CoreSession> Open(CancellationToken token = default)
    {
        return await CoreSession.FromConnectedPipeAsync(await OpenStreamAsync(token).ConfigureAwait(false), token, Clock).ConfigureAwait(false);
    }
    internal async Task<CoreSession> OpenSnapshot(object[] terminals, bool docs, bool remote = false,
        bool save = false, bool run = false, bool exec = false, bool terminalGet = false, object[]? machines = null)
    {
        var opening = Open();
        if (remote) machines ??= [Machine()];
        await Hello(docs: docs, machines: machines != null, save: save, run: run, exec: exec, terminalGet: terminalGet);
        if (machines != null) await ListMachines(machines);
        await Reply((await Request("events.subscribe")).Id, new { channel = 9, seq = 80, terminals });
        return await opening.WaitAsync(TimeSpan.FromSeconds(4));
    }
    internal async Task PollRemote(string id, string name, string state = "connected")
    {
        AdvancePoll();
        await ListMachines(Machine(name, id, state));
        await Fence();
    }
    internal static object Space(string id, string folder, params string[] terminals) => new { id, folder, terminals };
    internal static object Layout(params object[] spaces) => new { version = 1, value = new { schema = 1, spaces } };
    internal static void CheckDocument(JsonElement args, string? on)
    {
        Assert.AreEqual("porchlight", args.GetProperty("name").GetString());
        if (on == null) Assert.IsFalse(args.TryGetProperty("on", out _));
        else Assert.AreEqual(on, args.GetProperty("on").GetString());
    }
    internal async Task<int> ReadDocument(string? on = null)
    {
        var (id, args) = await Request("doc.get");
        CheckDocument(args, on);
        Assert.IsTrue(id >= 5);
        return id;
    }
    internal async Task ReplyLayout(params object[] spaces) => await Reply(await ReadDocument(), Layout(spaces));
    internal async Task<int> WriteDocumentEvent(int seq, object data, string? machine = null)
    {
        byte[] line = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new { seq, type = "doc", machine, data } }), 10];
        await Write(9, 0, line);
        return line.Length;
    }
    internal async Task<int> ChangedDocument(int seq, bool remote = false)
    {
        int bytes = await WriteDocumentEvent(seq, new { name = "porchlight" }, remote ? "studio" : null);
        int id = await ReadDocument(remote ? Studio : null);
        await Credit(9, bytes);
        return id;
    }
    internal async Task Missed(int seq, params object[] terminals) => await Credit(9, await WriteMissed(seq, terminals));
    internal async Task<int> WriteMissed(int seq, params object[] terminals)
    {
        byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(new { method = "missed", @params = new { seq, terminals } }), 10];
        await Write(9, 0, line); return line.Length;
    }
    internal async Task TerminalEvent(int seq, string address, string type, object? data) =>
        await Credit(9, await WriteTerminalEvent(seq, address, type, data));
    internal async Task<int> WriteTerminalEvent(int seq, string address, string type, object? data)
    {
        byte[] change = [..JsonSerializer.SerializeToUtf8Bytes(new { method = "event", @params = new {
            seq, type, terminal = address, data } }), 10];
        await Write(9, 0, change); return change.Length;
    }
    internal async Task<CoreSession> Connect(bool auto=true)
    {
        var task = Open(); await Hello(auto);
        await Call("events.subscribe"); await Subscribe(); return await task;
    }
    internal async Task<TerminalAttachment> Attach(CoreSession s, Action<char[]> consume, TerminalRef? target = null,
        uint channel = 4, AttachmentRole role = AttachmentRole.Workspace)
    {
        target ??= new(s.Identity.Id, Address);
        var address = s.Directory.AddressOf(target);
        var lease = s.Attach(target, 24, 80, consume, role);
        await Attached((await Request("terminal.attach")).Id, channel, address);
        Assert.IsTrue(await lease.Accepted.WaitAsync(deadline.Token)); return lease;
    }
    internal async Task Detach(TerminalAttachment lease, uint channel)
    {
        var close = lease.DisposeAsync(); Assert.IsEmpty(await Expect(channel,2));
        await Write(channel,2,[]); await close.AsTask().WaitAsync(deadline.Token);
        Assert.AreEqual(EndKind.Detached,(await lease.Completion).Kind);
    }
    // The credit fences all preceding inbound frames. Any stray outbound frame fails Expect.
    internal async Task Fence()
    {
        byte[] heartbeat = "{\"method\":\"heartbeat\",\"params\":{}}\n"u8.ToArray();
        await Write(9,0,heartbeat); await Credit(9,heartbeat.Length);
    }
    public void Dispose() { pipe.Dispose(); deadline.Dispose(); }
}

// Hold the first callback while the peer queues more frames. Read Text only after lease completion.
sealed class BlockedRenderer : IDisposable
{
    readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ManualResetEventSlim release = new();
    readonly System.Text.StringBuilder output = new();
    internal Task Entered => entered.Task;
    internal string Text => output.ToString();

    internal void Render(char[] chars)
    {
        entered.TrySetResult();
        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        output.Append(chars);
    }

    internal void Release() => release.Set();
    public void Dispose() => release.Dispose();
}
