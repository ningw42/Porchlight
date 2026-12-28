// Disposable, one control socket, one selected local block, serial requests only.
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Porchlight.Multiplexer;

namespace Porchlight.App;

sealed class Wire(string pipeName, string session_id, string block_id, Action<string> log) : IDisposable
{
    readonly HttpMessageInvoker http = new(new SocketsHttpHandler {
        UseProxy = false,
        ConnectCallback = async (_, ct) => {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(3000, ct);
            return pipe;
        }
    });
    ClientWebSocket control = null!;
    int request;
    const string subprotocol = "rex.data.terminal.v1";
    readonly CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
    CancellationToken Token => timeout.Token;

    async Task<ClientWebSocket> Connect(string path, string protocol)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol(protocol);
        ws.Options.Proxy = null;
        await ws.ConnectAsync(new Uri("ws://localhost/api/" + path), http, Token);
        if (ws.SubProtocol != protocol) throw new Exception("wrong WebSocket protocol");
        return ws;
    }

    public static async Task<byte[]> Message(ClientWebSocket ws, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        var buf = new byte[32768];
        while (bytes.Length < 4_000_000)
        {
            var r = await ws.ReceiveAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException();
            bytes.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return bytes.ToArray();
        }
        throw new InvalidDataException();
    }

    Task Send(object obj) => control.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(obj)), WebSocketMessageType.Text, true, Token);
    async Task<JsonNode> Read() => JsonNode.Parse(await Message(control, Token))!;

    public async Task Open()
    {
        if (!pipeName.StartsWith("rex-") || pipeName.Contains('\\') || pipeName.Contains('/')) throw new Exception("not local Rex");
        control = await Connect("control", "rex.control.v1");
        await Send(new { type = "hello", api_revision = 65, client = new { kind = "cli", name = "Porchlight-260", version = "0" } });
        var w = await Read();
        if ((string?)w["type"] != "welcome" || (int?)w["api_revision"] != 65) throw new Exception("not API 65");
    }

    async Task<JsonNode> Rpc(string method, object payload)
    {
        var id = (++request).ToString();
        await Send(new { type = "request", id, method, payload });
        while (true)
        {
            var r = await Read();
            if ((string?)r["type"] == "event") continue;
            if ((string?)r["id"] != id || r["error"] != null) throw new Exception($"{method}: {r["error"]?["code"]}");
            return r["payload"]!;
        }
    }
    Task<JsonNode> Term(string method, object args) => Rpc("com.superlogical.terminal." + method, new { session_id, block_id, args });
    public Task Write(string data) => Term("write", new { data });
    public Task Resize(TerminalSize size) => Term("resize", new { columns = size.Columns, rows = size.Rows });
    public Task Detach() => Rpc("session.detach", new { session_id });

    public async Task Attach()
    {
        var a = await Rpc("session.attach", new { session_id });
        if ((string?)a["view"]?["session_id"] != session_id || !a["view"]!.ToJsonString().Contains('"' + block_id + '"'))
            throw new Exception("wrong session or block");
        await Rpc("session.own_block", new { session_id, block_ids = new[] { block_id }, mode = "request" });
        var size = await Term("size", new { });
        if ((string?)size["owner"] != (string?)a["client_id"]) throw new Exception("not the owner");
        log($"attached owner {size["columns"]}x{size["rows"]}");
    }

    public async Task<(ClientWebSocket Socket, ulong Nonce)> Data()
    {
        var t = await Rpc("data.connect", new { session_id, block_id, data_ref_id = "terminal", subprotocol });
        var ticket = Convert.FromBase64String(t["ticket"]!.ToString().Replace('-', '+').Replace('_', '/') + "==");
        var data = await Connect("data", subprotocol);
        byte[] hello = [1, .. ticket];
        await data.SendAsync(new ArraySegment<byte>(hello), WebSocketMessageType.Binary, true, Token);
        var welcome = await Message(data, Token);
        if (welcome.Length != 32 || welcome[0] != 129) throw new Exception("data welcome");
        return (data, BitConverter.ToUInt64(welcome, 24));
    }

    public void Dispose() { control?.Dispose(); http.Dispose(); timeout.Dispose(); }
}

// Preserve all non-matching bytes, even for a split introducer, UTF-8 scalar or ST.
sealed class Live(ulong nonce, ITerminalOutput output, Action<string> log)
{
    readonly byte[] prefix = Encoding.ASCII.GetBytes($"\x1b_rex1;{nonce};");
    byte[] pending = [];
    public readonly MemoryStream Delivered = new();
    public int Metadata;
    public void Feed(byte[] next)
    {
        byte[] joined = pending.Length == 0 ? next : [.. pending, .. next];
        var rest = joined.AsSpan();
        while (!rest.IsEmpty)
        {
            var pos = rest.IndexOf(prefix);
            if (pos < 0)
            {
                var keep = Math.Min(rest.Length, prefix.Length - 1);
                while (keep > 0 && !prefix.AsSpan().StartsWith(rest[^keep..])) keep--;
                Emit(rest[..^keep]);
                rest = rest[^keep..];
                break;
            }
            Emit(rest[..pos]);
            rest = rest[pos..];
            var end = rest.IndexOf("\x1b\\"u8);
            if (end < 0) break;
            var json = JsonNode.Parse(rest[prefix.Length..end])!;
            log($"APC #{++Metadata} {json["type"]} {json["cols"]}x{json["rows"]}");
            rest = rest[(end + 2)..];
        }
        if (rest.Length > 65536) throw new InvalidDataException();
        pending = rest.ToArray();
    }
    void Emit(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        Delivered.Write(bytes);
        output.Write(bytes);
    }
}
