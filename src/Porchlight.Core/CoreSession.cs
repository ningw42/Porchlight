using System.Text.Json;
using System.Threading.Channels;

namespace Porchlight.Core;

public sealed record CoreIdentity(string Name, string Id, string Version);
public enum EndKind { Detached, Exited, Disconnected }
public sealed record SessionEnd(EndKind Kind, string Message)
{
    // Includes cancellation before an attachment starts, not a gateway refusal.
    public static SessionEnd LocalDetach { get; } = new(EndKind.Detached, "Detached.") { IsLocalDetach = true };
    public bool IsLocalDetach { get; private init; }
}

/// One existing pipe and catalog, with one lease per visited workspace terminal and one auxiliary slot.
/// Connection loss, unlike the end of a terminal stream, requires a new session.
public sealed partial class CoreSession : IAsyncDisposable
{
    readonly Stream pipe, reader;
    readonly CancellationTokenSource stop = new();
    readonly TerminalCatalog catalog = new();
    readonly object gate = new();
    // A single writer merges connection and lease frames in enqueue order. The signal
    // carries no data: retiring a lease discards its entire backlog, including credits.
    readonly Channel<bool> writable = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });
    readonly Outbox control = new();
    long writeOrder;
    readonly TaskCompletionSource<SessionEnd> gatewayEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<SessionEnd> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly List<TerminalAttachment> attachments = [];
    uint events;
    string? fault;
    bool helloAuto, closing, finished;
    bool Stopping => closing || finished || stop.IsCancellationRequested; // Under gate.
    const int MachineListId = 4;
    IReadOnlyList<Machine> machines = [];
    MachineDirectory directory = new([], []);
    readonly TimeProvider time;
    ITimer? machinePoll;
    bool supportsDocuments, supportsCheckout, supportsLabel;
    ulong publishedSeq, machinesConfirmedThrough;
    ulong? machineListRequestedAt;
    // Odd IDs are unique user actions, allocated under gate.
    // Even IDs >= 6 remain reader-owned metadata requests.
    int nextActionId = 3, nextMetadataId = 6;
    int NextActionId() { int id = nextActionId; nextActionId = checked(id + 2); return id; }
    // Only one unacknowledged mutation per method. Attach has its own channel/lifetime contract.
    sealed record Mutation(string Method, TaskCompletionSource<JsonElement> Reply);
    readonly Dictionary<int, Mutation> mutations = [];
    readonly CheckoutNames checkoutNames;
    int NextMetadataId() { int id = nextMetadataId; nextMetadataId = checked(id + 2); return id; }
    public bool SupportsMachineList { get; private set; }
    public bool SupportsKill { get; private set; }
    public MachineDirectory Directory { get { lock (gate) return directory; } }
    SelectedTabExit? selectedExit;
    public void TrackSelection(SelectedTabExit? selection)
    {
        lock (gate)
        {
            selectedExit = selection;
            selection?.ObservePlacement(directory);
        }
    }
    public IReadOnlyList<LiveTerminal> Terminals => Directory.Terminals;
    readonly AgentLedger ledger;
    public IReadOnlyList<Agent> Agents { get { lock (gate) return ledger.Agents(directory); } }
    public void Watch(TerminalRef? watched)
    {
        lock (gate)
        {
            if (Stopping) return;
            // A queued activation can outlive both CLOSE and the lease it was watching.
            bool eligible = watched != null && !attachments.Exists(a => a.Role == AttachmentRole.Auxiliary && !a.Detaching) &&
                attachments.Exists(a => a.Role == AttachmentRole.Workspace && a.Channel != 0 && !a.Detaching && a.Target == watched);
            ledger.Watch(eligible ? watched : null);
        }
    }
    public IReadOnlyList<NotificationChange> DrainNotifications() { lock (gate) return ledger.Drain(); }
    public CoreIdentity Identity { get; private set; } = null!;
    /// The pipe is closed and the live catalog is empty. Render callbacks may still be running.
    public Task<SessionEnd> GatewayEnded => gatewayEnded.Task;
    /// Full teardown, including all attachment render workers.
    public Task<SessionEnd> Completion => ended.Task;
    public event Action? CatalogChanged; // Reader or turn-settle timer; marshal to UI, then read the projections.

    CoreSession(Stream pipe, TimeProvider time)
    {
        this.pipe = pipe;
        reader = new BufferedStream(pipe, 16384);
        this.time = time;
        checkoutNames = new(time);
        ledger = new(settle => time.CreateTimer(_ => {
            lock (gate) if (closing || finished || !settle()) return;
            CatalogChanged?.Invoke();
        }, null, TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan), SendSeen);
    }

    internal static async Task<CoreSession> FromConnectedPipeAsync(Stream pipe, CancellationToken token = default, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        CoreSession? session = null;
        try
        {
            session = new(pipe, time ?? TimeProvider.System);
            token.ThrowIfCancellationRequested();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), session.time);
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            await session.Negotiate(setup.Token).ConfigureAwait(false);
            _ = Task.Run(session.Run);
            return session;
        }
        catch (Exception e)
        {
            if (session != null)
            {
                lock (session.gate) { session.finished = true; session.ledger.Close(); }
                session.DisposePipe(); session.stop.Dispose();
            }
            else pipe.Dispose();
            token.ThrowIfCancellationRequested();
            throw e switch {
                CoreException safe => safe,
                TimeoutException or OperationCanceledException => new CoreException("Core did not answer. Check that HerdR is running at the selected pipe, then reconnect."),
                UnauthorizedAccessException => new CoreException("Access denied. Run as the core's desktop user and verify its pipe."),
                _ => new CoreException("Cannot negotiate with this pipe. Verify the endpoint and that the running core supports generation 1 framed events and attach.")
            };
        }
    }

    async Task Negotiate(CancellationToken ct)
    {
        await pipe.WriteAsync(Wire.Request(1, "hello", new { generation = 1, framed = true }), ct).ConfigureAwait(false);
        await pipe.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
        var h = Wire.Result(await Wire.LineAsync(reader, ct).ConfigureAwait(false), 1, "hello");
        if (h.GetProperty("generation").GetInt32() != 1 || !Wire.Flag(h,"framed") ||
            !Wire.Contains(h,"methods","events.subscribe") || !Wire.Contains(h,"methods","terminal.attach"))
            throw new CoreException("Incompatible core. Select a running generation 1 core with framed events.subscribe and terminal.attach.");
        var core = h.GetProperty("core");
        if (core.GetProperty("id").GetString() is not { Length: > 0 } id) throw new InvalidDataException();
        Identity = new(core.GetProperty("name").GetString() ?? "unnamed", id, h.GetProperty("version").GetString() ?? "unknown");
        helloAuto = Wire.Contains(h,"features","automatic_input");
        SupportsMachineList = Wire.Contains(h, "methods", "machine.list");
        SupportsKill = Wire.Contains(h, "methods", "terminal.kill");
        supportsLabel = Wire.Contains(h, "methods", "terminal.label");
        SupportsCreate = Wire.Contains(h, "methods", "terminal.run");
        supportsDocuments = Wire.Contains(h, "methods", "doc.get");
        supportsLayoutWrites = supportsDocuments && Wire.Contains(h, "methods", "doc.set");
        supportsTerminalGet = Wire.Contains(h, "methods", "terminal.get");
        supportsCheckout = supportsDocuments && Wire.Contains(h, "methods", "machine.exec");
        JsonElement? listing = null;
        if (SupportsMachineList)
        {
            // Before subscribing, so this reply cannot race any stream traffic.
            await Wire.WriteAsync(pipe, MachineListRequest(), ct).ConfigureAwait(false);
            var reply = await Wire.ReadAsync(reader, ct).ConfigureAwait(false);
            if (reply.Channel != 0 || reply.Kind != Kind.Data) throw new InvalidDataException();
            listing = Wire.Result(reply.Bytes, MachineListId, "machine.list");
        }
        machines = MachineDirectory.ReadMachines(Identity, listing);
        await Wire.WriteAsync(pipe, new(0, Kind.Data, Wire.Request(2, "events.subscribe", new { })), ct).ConfigureAwait(false);
        // Event stream (unlike attach) can beat the RPC result. Buffer at most its initial credit.
        var early = new List<Frame>(); int bytes = 0;
        Frame f;
        while ((f = await Wire.ReadAsync(reader, ct).ConfigureAwait(false)).Channel != 0)
        {
            if (f.Kind != Kind.Data || (bytes += f.Bytes.Length) > Wire.Window || early.Count == 256) throw new InvalidDataException();
            early.Add(f);
        }
        if (f.Kind != Kind.Data) throw new InvalidDataException();
        var sub = Wire.Result(f.Bytes, 2, "events.subscribe");
        events = Wire.Channel(sub); catalog.Snapshot(sub);
        machinesConfirmedThrough = catalog.Sequence;
        if (supportsDocuments) RefreshDocuments(); // Queued until negotiation ends; covers snapshot and early events.
        UpdateCatalog(); // Establish the subscription baseline before replaying early live events.
        foreach (var e in early)
        {
            if (e.Channel != events) throw new InvalidDataException();
            catalog.Consume(e.Bytes, ObserveCatalog);
            if (e.Bytes.Length != 0) await Wire.WriteAsync(pipe, Wire.Credit(e), ct).ConfigureAwait(false);
        }
        if (supportsCheckout) catalog.TerminalChanged += checkoutNames.MarkRouteChanged;
        if (supportsDocuments)
        {
            catalog.DocumentChanged += alias => {
                var machine = machines.FirstOrDefault(m => m.Available && m.RouteAlias == alias);
                if (machine != null) RequestDocument(machine);
            };
            catalog.DocumentsMissed += RefreshDocuments;
        }
        lock (gate) ScheduleMachinePoll();
    }

    // Called after negotiation or a processed list reply, under gate. Explicit refreshes
    // consume the same one-shot timer and in-flight slot as automatic refreshes.
    void ScheduleMachinePoll()
    {
        if (Stopping || !machines.Any(m => m.State == "connecting")) return;
        ITimer? scheduled = null;
        machinePoll = scheduled = time.CreateTimer(_ => {
            // Dispose cannot retract an old callback already waiting for gate.
            lock (gate) if (machinePoll == scheduled) RefreshMachines();
        }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
    }

    void CancelMachinePoll() { machinePoll?.Dispose(); machinePoll = null; }

    static Frame MachineListRequest() => new(0, Kind.Data, Wire.Request(MachineListId, "machine.list", new { }));

    public void RefreshMachines()
    {
        lock (gate)
        {
            if (!SupportsMachineList || machineListRequestedAt != null || Stopping) return;
            CancelMachinePoll();
            // Only observations predating this request can be confirmed by its reply.
            machineListRequestedAt = publishedSeq;
            Enqueue(MachineListRequest());
        }
    }

    void CheckConnected()
    {
        if (Stopping) throw new CoreException("Connection closed. Reconnect and select again.");
    }

    Machine? AvailableMachine(string machineId, string address)
    {
        var alias = LiveTerminal.AliasOf(address);
        return machines.FirstOrDefault(m => m.Available && m.Id == machineId && m.RouteAlias == alias);
    }

    // Called under gate. A refreshed machine list may already have retired a still-visible alias.
    string? TerminalRoute(string address, string expectedMachineId, AttachmentRole role = AttachmentRole.Workspace)
    {
        if (!directory.Contains(address, role)) return null;
        // Pin the outbound route even if a later refresh reassigns this alias.
        return AvailableMachine(expectedMachineId, address)?.RouteOf(LiveTerminal.LocalIdOf(address));
    }

    string RequireTerminalRoute(string address, string expectedMachineId, AttachmentRole role = AttachmentRole.Workspace) =>
        TerminalRoute(address, expectedMachineId, role) ??
        throw new CoreException("That program or machine is no longer available. Select a live terminal on the intended machine.");

    int? SendSeen(TerminalRef target, ulong turn)
    {
        if (!supportsLabel || Stopping || TerminalRoute(target.Address, target.MachineId) is not { } route) return null;
        int id = NextActionId();
        Enqueue(new(0, Kind.Data, Wire.Request(id, "terminal.label", new { terminal = route,
            labels = new Dictionary<string, string> { [LiveTerminal.SeenLabel] = turn.ToString(System.Globalization.CultureInfo.InvariantCulture) } })));
        return id;
    }

    // Caller holds gate through route validation and enqueue. The reader retires the slot only
    // on a matching reply or disconnect, even if a caller stops waiting for its result.
    Task<JsonElement> SendMutation(string method, object args)
    {
        if (mutations.Values.Any(m => m.Method == method)) throw new CoreException($"A {method} request is already awaiting confirmation.");
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id = NextActionId();
        mutations.Add(id, new(method, reply));
        Enqueue(new(0, Kind.Data, Wire.Request(id, method, args)));
        return reply.Task;
    }

    /// Requests termination, not removal. Only the event stream changes the catalog. Completes on the
    /// core's answer or disconnect, however late; the single slot stays held until then.
    public async Task KillTerminalAsync(string address, string expectedMachineId)
    {
        ArgumentNullException.ThrowIfNull(expectedMachineId);
        Task<JsonElement> reply;
        lock (gate)
        {
            CheckConnected();
            if (!SupportsKill) throw new CoreException("This core does not support terminal.kill.");
            reply = SendMutation("terminal.kill", new { terminal = RequireTerminalRoute(address, expectedMachineId) });
        }
        try
        {
            if ((await reply.ConfigureAwait(false)).TryGetProperty("error", out _))
                throw new CoreException("Core refused terminal.kill. Check the program's state in HerdR.");
        }
        catch (OperationCanceledException) { throw new CoreException("Connection closed before terminal.kill was confirmed."); }
    }

    public TerminalAttachment Attach(string address, int rows, int cols, Action<char[]> consume, string expectedMachineId,
        AttachmentRole role = AttachmentRole.Workspace)
    {
        TerminalAttachment.CheckSize(rows, cols);
        ArgumentNullException.ThrowIfNull(consume);
        ArgumentNullException.ThrowIfNull(expectedMachineId);
        lock (gate)
        {
            CheckConnected();
            if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));
            var target = new TerminalRef(expectedMachineId, address);
            if (attachments.Exists(a => a.Role == role && (role == AttachmentRole.Auxiliary || a.Target == target)))
                throw new CoreException("Detach the current viewer before replacing it.");
            string route = RequireTerminalRoute(address, expectedMachineId, role);
            int id = NextActionId();
            var lease = new TerminalAttachment(this, id, target, consume, role);
            attachments.Add(lease);
            if (role == AttachmentRole.Auxiliary) ledger.Watch(null);
            ArmDeadline(lease, detach: false);
            Enqueue(new(0, Kind.Data, Wire.Request(id, "terminal.attach", new { terminal = route, rows, cols, history = 2000, observe = false })));
            return lease;
        }
    }

    internal sealed class Outbox
    {
        readonly Queue<(long Order, Frame Frame)> frames = new();
        int bytes;
        internal long NextOrder => frames.TryPeek(out var head) ? head.Order : long.MaxValue;
        internal bool Fits(int size) => frames.Count < 1024 && size <= Wire.MaxFrame - bytes;
        internal void Add(long order, Frame frame) { frames.Enqueue((order, frame)); bytes += frame.Bytes.Length; }
        internal Frame Take() { var frame = frames.Dequeue().Frame; bytes -= frame.Bytes.Length; return frame; }
        internal void Clear() { frames.Clear(); bytes = 0; }
    }

    // All outbox operations run under gate. No control callback waits for pipe I/O.
    // Check lease identity and capacity before copying caller-owned input.
    internal void Send(TerminalAttachment lease, Kind kind, ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            if (!attachments.Contains(lease) || lease.Detaching || Stopping) return;
            if (!FitsOrRetire(lease, bytes.Length)) return;
            Queue(lease.Writes, new(0, kind, bytes.ToArray()));
        }
    }

    bool FitsOrRetire(TerminalAttachment lease, int size)
    {
        if (lease.Writes.Fits(size)) return true;
        lease.Writes.Clear();
        BeginDetach(lease);
        RetireRenderer(lease, new(EndKind.Disconnected, "Output to the terminal backed up. Reselect it to reconnect."));
        return false;
    }

    void Enqueue(Frame f)
    {
        if (control.Fits(f.Bytes.Length)) Queue(control, f);
        else { fault = "Output to the core backed up; reconnect rather than losing input silently."; stop.Cancel(); }
    }

    // A lease can always append its one empty CLOSE, even at capacity.
    void Queue(Outbox outbox, Frame f)
    {
        outbox.Add(writeOrder++, f);
        writable.Writer.TryWrite(true);
    }

    async Task WriteLoop(CancellationToken ct)
    {
        await foreach (var _ in writable.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Frame f;
                lock (gate)
                {
                    TerminalAttachment? next = null;
                    foreach (var a in attachments)
                        if (a.Channel != 0 && a.Writes.NextOrder < (next?.Writes.NextOrder ?? control.NextOrder)) next = a;
                    if (next != null) f = next.TakeWrite();
                    else if (control.NextOrder != long.MaxValue) f = control.Take();
                    else break;
                }
                // One in-flight frame already names its channel; even a subsequent attach
                // request cannot overtake it on this pipe.
                await Wire.WriteAsync(pipe, f, ct).ConfigureAwait(false);
            }
    }

    async Task Run()
    {
        var r = ReadLoop(stop.Token); var w = WriteLoop(stop.Token);
        SessionEnd end;
        try
        {
            if (await Task.WhenAny(r, w).ConfigureAwait(false) == w) await w.ConfigureAwait(false);
            end = await r.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (gate) end = closing && fault == null ? new(EndKind.Detached, "Viewer closed; no program exit confirmed.") :
                new(EndKind.Disconnected, fault ?? (ex is CoreException ? ex.Message : "Connection lost or invalid stream. Check the core and reconnect; no program exit confirmed."));
        }
        lock (gate)
        {
            finished = true;
            CancelMachinePoll();
            foreach (var call in mutations.Values) call.Reply.SetCanceled();
            mutations.Clear();
            foreach (var lease in attachments)
            {
                ClearDeadline(lease);
                // Seal the queue under the same gate as dequeue, even if the writer failed first.
                lease.Detaching = true;
                if (end.Kind == EndKind.Disconnected) lease.DiscardOutput();
            }
            writable.Writer.TryComplete(); stop.Cancel();
        }
        // Async pipe operations observe stop. Join first; disposing a duplex BufferedStream
        // after closing its underlying PipeStream can throw while forwarding Flush.
        try { await Task.WhenAll(r, w).ConfigureAwait(false); } catch { /* end above is authoritative */ }
        DisposePipe();
        List<Task> renderers = [];
        lock (gate)
        {
            control.Clear();
            foreach (var lease in attachments.ToArray())
            {
                if (lease.Renderer is not { } renderer) FinishAttachment(lease, end);
                else
                {
                    // A scheduled or decoding worker still needs joining, but only an admitted
                    // callback can keep the lease alive once output has been discarded.
                    lease.WireEnd ??= end;
                    lease.Writes.Clear();
                    if (end.Kind == EndKind.Disconnected && !lease.InCallback) lease.Finish(lease.WireEnd);
                    renderers.Add(renderer);
                }
            }
            directory = new([], []);
            ledger.Close();
        }
        try { if (end.Kind == EndKind.Disconnected) CatalogChanged?.Invoke(); }
        finally
        {
            gatewayEnded.SetResult(end);
            await Task.WhenAll(renderers).ConfigureAwait(false);
            stop.Dispose();
            ended.SetResult(end);
        }
    }

    void DisposePipe()
    {
        catalog.ClearPartialLine(); // An invalid or interrupted event must not outlive the reader.
        try { reader.Dispose(); } // BufferedStream owns and closes the pipe (even when Flush fails).
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    async Task<SessionEnd> ReadLoop(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = Wire.ReadAsync(reader, ct);
            await ResumeProbesAfterLaunchAsync(read).ConfigureAwait(false);
            var f = await read.ConfigureAwait(false);
            if (f.Channel == 0 && f.Kind == Kind.Data)
            {
                var reply = Wire.Parse(f.Bytes);
                int id = reply.GetProperty("id").GetInt32();
                switch (id)
                {
                    case >= 3 when (id & 1) != 0:
                        bool catalogChanged = AcceptAction(id, reply);
                        if (catalogChanged) CatalogChanged?.Invoke();
                        break;
                    case MachineListId: AcceptMachines(reply); break;
                    case >= 6 when id < nextMetadataId:
                        if (checkoutNames.Receive(id, reply)) PublishCatalog();
                        else if (!AcceptTerminal(id, reply)) AcceptDocument(id, reply);
                        break;
                    default: throw new InvalidDataException("Unexpected RPC response.");
                }
                continue;
            }
            if (f.Channel == events && f.Kind == Kind.Data)
            {
                if (catalog.Consume(f.Bytes, ObserveCatalog)) CatalogChanged?.Invoke();
                lock (gate) if (!closing && f.Bytes.Length != 0) Enqueue(Wire.Credit(f));
                continue;
            }

            SessionEnd end;
            lock (gate)
            {
                var lease = OnChannel(f.Channel) ?? throw new InvalidDataException("Unexpected stream channel.");
                if (f.Kind == Kind.Data)
                {
                    if (!lease.Detaching && f.Bytes.Length != 0) QueueRender(lease, f);
                    continue;
                }
                if (f.Kind != Kind.Close) throw new InvalidDataException();
                ClearDeadline(lease);
                end = lease.WireEnd = lease.Closed(f.Bytes);
                if (end.Kind == EndKind.Exited)
                {
                    // Withdraw the notice before completion, but flush the decoder after all preceding DATA.
                    ledger.PaneExited(lease.Target);
                    if (!lease.Detaching) QueueRender(lease, new(f.Channel, Kind.Close, []));
                }
                if (!lease.Detaching) ledger.Unwatch(lease.Target);
                lease.Detaching = true;
                lease.Writes.Clear();
                if (lease.Renderer == null) FinishAttachment(lease, end);
                if (closing && !PipeNeeded()) return new(EndKind.Detached, "Detached.");
            }
            if (end.Kind == EndKind.Exited) CatalogChanged?.Invoke();
        }
    }

    // One ordered drain per busy lease. The remote credit window bounds the bytes
    // retained per renderer; the pipe reader never waits for a native callback.
    void QueueRender(TerminalAttachment lease, Frame frame)
    {
        if ((lease.PendingBytes += frame.Bytes.Length) > Wire.Window) throw new InvalidDataException("Exceeded terminal credit.");
        lease.Output.Enqueue(frame);
        lease.Renderer ??= Task.Run(() => Render(lease));
    }

    void Render(TerminalAttachment lease)
    {
        while (true)
        {
            Frame frame;
            lock (gate)
            {
                if (!lease.Output.TryDequeue(out frame))
                {
                    lease.Renderer = null;
                    if (lease.WireEnd is { } end) FinishAttachment(lease, end);
                    else if (lease.EarlyEnd is { } early) lease.Finish(early);
                    return;
                }
            }
            try { lease.Render(frame.Bytes, frame.Kind == Kind.Close, gate); }
            catch (Exception)
            {
                lock (gate)
                {
                    lease.Output.Clear();
                    if (!lease.Detaching && !Stopping)
                    {
                        BeginDetach(lease);
                        RetireRenderer(lease, new(EndKind.Disconnected, "Could not render terminal output. Reselect it to reconnect."));
                    }
                }
                continue;
            }
            lock (gate)
            {
                lease.PendingBytes -= frame.Bytes.Length;
                if (!lease.Detaching && !Stopping && FitsOrRetire(lease, sizeof(uint))) Queue(lease.Writes, Wire.Credit(frame));
            }
        }
    }

    bool ObserveCatalog(CatalogEvent change, bool changed)
    {
        // A later removal can settle a lost terminal that was already absent from the live list.
        if (changed || change.Kind == CatalogEventKind.Replacement || supportsTerminalGet && change.Kind == CatalogEventKind.Removal)
        {
            UpdateCatalog(change);
            return true;
        }
        lock (gate) return ledger.ObserveUnchanged(change);
    }

    void AcceptMachines(JsonElement reply)
    {
        var previous = machines;
        lock (gate)
        {
            if (machineListRequestedAt == null) throw new InvalidDataException();
            machines = MachineDirectory.ReadMachines(Identity, Wire.Result(reply, MachineListId, "machine.list"));
        }
        bool changed = !previous.SequenceEqual(machines);
        if (changed)
        {
            // Retire the prior binding, not full records buffered since the last confirmed listing.
            foreach (var old in previous)
                if (!old.IsLocal && !machines.Any(m => m.Name == old.Name && m.Id == old.Id)) catalog.RetireRoute(old, machinesConfirmedThrough);
            if (supportsDocuments)
            {
                foreach (var old in previous.Except(machines).Where(m => m.Available)) RetireLayout(old);
                foreach (var added in machines.Except(previous).Where(m => m.Available)) RequestDocument(added);
            }
            UpdateCatalog();
        }
        lock (gate)
        {
            machinesConfirmedThrough = machineListRequestedAt.Value;
            machineListRequestedAt = null;
            ScheduleMachinePoll();
        }
        if (changed) CatalogChanged?.Invoke();
    }

    // Null means an ordinary JSON-RPC refusal; malformed responses still fail closed.
    static JsonElement? ActionResult(JsonElement reply)
    {
        if (reply.GetProperty("jsonrpc").GetString() != "2.0") throw new InvalidDataException("Unexpected RPC response.");
        if (!reply.TryGetProperty("error", out var error)) return reply.GetProperty("result");
        if (reply.TryGetProperty("result", out _) || error.ValueKind != JsonValueKind.Object ||
            !error.GetProperty("code").TryGetInt32(out _) || error.GetProperty("message").ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Invalid RPC error.");
        return null;
    }

    static string? ErrorKind(JsonElement reply) =>
        reply.TryGetProperty("error", out var error) && error.TryGetProperty("data", out var data)
            ? Wire.Text(data, "kind") : null;

    TerminalAttachment? OnChannel(uint channel)
    {
        if (channel != 0)
            foreach (var lease in attachments)
                if (lease.Channel == channel && lease.WireEnd == null) return lease;
        return null;
    }

    bool AcceptAction(int id, JsonElement reply)
    {
        lock (gate)
        {
            var response = ActionResult(reply);
            if (ledger.AcceptSeen(id, response != null, out var changed)) return changed;
            if (mutations.Remove(id, out var call))
            {
                if (call.Method == "terminal.run" && response is { } run) ProtectPendingPlacement(run);
                call.Reply.SetResult(reply);
                return false;
            }
            var lease = attachments.Find(a => a.Channel == 0 && a.RequestId == id)
                ?? throw new InvalidDataException("Unexpected action reply.");
            stop.Token.ThrowIfCancellationRequested();
            if (response is not { } result)
            {
                FinishAttachment(lease, new(EndKind.Detached, "Core refused the attachment. Select a live program."));
                return false;
            }
            var ch = Wire.Channel(result);
            string address = lease.Target.Address;
            bool available = AvailableMachine(lease.Target.MachineId, address) != null;
            // A retired route can still answer its pinned request. Only use that grant
            // to CLOSE, and only keep this pipe if another viewer needs it.
            if (ch == events || OnChannel(ch) != null || result.GetProperty("terminal").GetProperty("address").GetString() != address ||
                !available && (!lease.Detaching || !PipeNeeded(lease)))
                throw new CoreException("Unexpected attach channel or terminal identity. Reconnect and reselect.");
            lease.Grant(ch, available, helloAuto && Wire.Flag(result, "automatic_input"));
            if (lease.Detaching)
            {
                // Preserve an in-flight detach deadline. A grant after timeout has none.
                if (lease.Deadline == null) ArmDeadline(lease, detach: true);
                Queue(lease.Writes, new(ch, Kind.Close, []));
            }
            else { ClearDeadline(lease); writable.Writer.TryWrite(true); }
            return false;
        }
    }

    // Release only after both the wire and the last renderer callback are done.
    void FinishAttachment(TerminalAttachment lease, SessionEnd end)
    {
        ClearDeadline(lease); attachments.Remove(lease); lease.Writes.Clear(); lease.Finish(end);
        // A timed-out slot was reserved only to protect a surviving viewer.
        if (!Stopping && !PipeNeeded() && attachments.Find(a => a.Deadline == null && a.WireEnd == null && a.EarlyEnd != null)?.EarlyEnd is { } stranded)
        {
            fault ??= stranded.Message;
            stop.Cancel();
        }
    }

    void RetireRenderer(TerminalAttachment lease, SessionEnd end)
    {
        lease.EarlyEnd ??= end;
        if (lease.Renderer == null) lease.Finish(lease.EarlyEnd);
    }

    static void ClearDeadline(TerminalAttachment lease) { lease.Deadline?.Dispose(); lease.Deadline = null; }
    void ArmDeadline(TerminalAttachment lease, bool detach)
    {
        ClearDeadline(lease);
        ITimer? timer = null;
        lease.Deadline = timer = time.CreateTimer(_ => {
            lock (gate)
            {
                // Dispose does not retract a timer callback already waiting for gate.
                if (lease.Deadline != timer || finished || stop.IsCancellationRequested) return;
                ClearDeadline(lease);
                string message = detach ? "Detach was not confirmed. Reconnect; no program exit confirmed." : "Core did not answer terminal.attach. Reconnect and reselect.";
                if (!PipeNeeded(lease))
                {
                    if (!closing) fault = message;
                    stop.Cancel(); // No other viewer needs this uncertain pipe.
                    return;
                }
                // Do not reuse an uncertain channel. The other pane can keep streaming
                // while we discard late DATA and finish the CLOSE handshake in place.
                lease.Detaching = true;
                if (lease.Channel == 0) lease.Writes.Clear();
                RetireRenderer(lease, closing ? new(EndKind.Detached, "Viewer closed; no program exit confirmed.") : new(EndKind.Disconnected, message));
            }
        }, null, TimeSpan.FromSeconds(detach ? 2 : 10), Timeout.InfiniteTimeSpan);
    }

    void BeginDetach(TerminalAttachment lease)
    {
        if (lease.Detaching) return;
        lease.Detaching = true;
        lease.Output.Clear();
        ledger.Unwatch(lease.Target);
        ArmDeadline(lease, detach: true);
        if (lease.Channel == 0) lease.Writes.Clear(); // do not send any pre-grant input
        else Queue(lease.Writes, new(lease.Channel, Kind.Close, []));
    }

    internal ValueTask Detach(TerminalAttachment lease)
    {
        lock (gate) if (attachments.Contains(lease) && !finished && !stop.IsCancellationRequested) BeginDetach(lease);
        return new(lease.Completion);
    }

    // Pending grants need the pipe during normal operation, but never delay shutdown.
    bool PipeNeeded(TerminalAttachment? except = null) =>
        attachments.Exists(a => a != except && a.WireEnd == null && a.EarlyEnd == null && (!closing || a.Channel != 0));

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (!closing && !finished)
            {
                closing = true;
                CancelMachinePoll();
                foreach (var lease in attachments) BeginDetach(lease);
                if (!PipeNeeded()) stop.Cancel();
            }
        }
        return new(Completion);
    }
}
