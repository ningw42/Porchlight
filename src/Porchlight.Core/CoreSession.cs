using System.Text.Json;
using System.Threading.Channels;
using Porchlight.Multiplexer;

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
    readonly List<AttachmentLease> attachments = [];
    uint events;
    string? fault;
    bool helloAuto, closing, finished;
    bool Stopping => closing || finished || stop.IsCancellationRequested; // Under gate.
    const int MachineListId = 4;
    MachineDirectory directory = new([], []);
    readonly TimeProvider time;
    MachineWatch? machineWatch;
    bool supportsDocuments, supportsCheckout, supportsLabel;
    ulong machinesConfirmedThrough;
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

    // Capture under gate, including the first read. Only immutable inputs cross to the publisher;
    // projection and observer callbacks run outside the gate.
    internal sealed record CatalogState(MachineDirectory Directory, IReadOnlyList<Agent> Agents, bool CanCreate, bool CanKill,
        string? EndMessage);
    string? catalogEnd;
    Func<CatalogState, Action>? catalogSubscriber;
    bool awaitingPublication;

    internal void SubscribeCatalog(Func<CatalogState, Action> capture)
    {
        Action? publish;
        lock (gate)
        {
            if (catalogSubscriber != null) throw new InvalidOperationException("This session already has a catalog subscriber.");
            catalogSubscriber = capture;
            publish = CaptureCatalog();
        }
        publish?.Invoke();
    }

    // Under gate. The returned action belongs to this capture, including the final empty catalog.
    Action? CaptureCatalog()
    {
        if (catalogSubscriber is not { } capture) return null;
        if (catalogEnd != null) catalogSubscriber = null;
        return capture(new(directory, ledger.Agents(directory), SupportsCreate, SupportsKill, catalogEnd));
    }

    // Unlike a general catalog invalidation, an unwatch can reverse a watch before the caller
    // releases the thread. Capture each changed row set before another writer can enter.
    void WatchChanged()
    {
        if (CaptureCatalog() is { } publish)
            ThreadPool.QueueUserWorkItem(static notify => notify(), publish, preferLocal: false);
    }

    internal void FailCatalog(string diagnostic)
    {
        lock (gate)
        {
            fault = diagnostic;
            if (!finished) stop.Cancel();
        }
    }

    void NotifyCatalogChanged()
    {
        Action? publish;
        MachineDirectory captured;
        lock (gate)
        {
            captured = directory;
            publish = CaptureCatalog();
        }
        publish?.Invoke();
        // A turn-settle timer can publish concurrently with the reader. Only release
        // placement waiters for a directory that has actually reached the adapter.
        lock (gate) if (directory == captured) awaitingPublication = false;
        CatalogChanged?.Invoke();
    }

    public void Watch(TerminalRef? watched)
    {
        lock (gate)
        {
            if (Stopping) return;
            // A queued activation can outlive both CLOSE and the lease it was watching.
            bool eligible = watched != null && !attachments.Exists(a => a.Role == AttachmentRole.Auxiliary && !a.IsEnding) &&
                attachments.Exists(a => a.Role == AttachmentRole.Workspace && a.Channel != 0 && !a.IsEnding && a.Target == watched);
            if (ledger.Watch(eligible ? watched : null)) WatchChanged();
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
            NotifyCatalogChanged();
        }, null, TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan), SendSeen);
    }

    internal static async Task<CoreSession> FromConnectedPipeAsync(Stream pipe, CancellationToken token, TimeProvider time,
        Action<CoreSession>? onConnected = null)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        CoreSession? session = null;
        try
        {
            session = new(pipe, time);
            token.ThrowIfCancellationRequested();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), session.time);
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            await session.Negotiate(setup.Token).ConfigureAwait(false);
            // Publish the negotiated baseline before the reader can consume an immediate disconnect.
            onConnected?.Invoke(session);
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
                TimeoutException or OperationCanceledException => new CoreException("herdr-core did not answer. Check that it is running at the selected pipe, then reconnect."),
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
        var id = core.GetProperty("id").GetString();
        if (!Machine.ValidId(id)) throw new InvalidDataException();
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
        catalog.Routes = MachineDirectory.ReadRoutes(Identity, listing);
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
        if (SupportsMachineList)
        {
            machineWatch = new(time, gate, () => { if (!Stopping) Enqueue(MachineListRequest()); });
            catalog.TerminalHeld += target => { lock (gate) ledger.Hold(target); };
            catalog.UnavailableAlias += machineWatch.ObserveAlias;
            catalog.Resynced += machineWatch.Missed;
        }
        if (supportsDocuments) RefreshDocuments(); // Queued until negotiation ends; covers snapshot and early events.
        UpdateCatalog(); // Establish the subscription baseline before replaying early live events.
        foreach (var e in early)
        {
            if (e.Channel != events) throw new InvalidDataException();
            catalog.Consume(e.Bytes, ObserveCatalog);
            if (e.Bytes.Length != 0) await Wire.WriteAsync(pipe, Wire.Credit(e), ct).ConfigureAwait(false);
        }
        if (supportsDocuments)
        {
            catalog.DocumentChanged += alias => {
                if (catalog.Routes.FindAlias(alias) is { Available: true } machine) RequestDocument(machine);
            };
            catalog.Resynced += RefreshDocuments;
        }
        lock (gate) machineWatch?.Start(directory, catalog.Sequence, catalog.HasHolds);
    }

    static Frame MachineListRequest() => new(0, Kind.Data, Wire.Request(MachineListId, "machine.list", new { }));

    void CheckConnected()
    {
        if (Stopping) throw new CoreException("Connection closed. Reconnect and select again.");
    }

    // Under gate, the latest listing may already have retired a still-visible machine.
    Machine? AvailableMachine(string machineId) => catalog.Routes.Machines.FirstOrDefault(m => m.Id == machineId && m.Available);

    Machine? TerminalMachine(TerminalRef target, AttachmentRole role = AttachmentRole.Workspace) =>
        directory.Contains(target, role) ? AvailableMachine(target.MachineId) : null;

    Machine RequireTerminalMachine(TerminalRef target, AttachmentRole role = AttachmentRole.Workspace) =>
        TerminalMachine(target, role) ??
        throw new CoreException("That program or machine is no longer available. Select a live terminal on the intended machine.");

    int? SendSeen(TerminalRef target, ulong turn)
    {
        if (!supportsLabel || Stopping || TerminalMachine(target) is not { } machine) return null;
        int id = NextActionId();
        Enqueue(new(0, Kind.Data, Wire.Request(id, "terminal.label", new { terminal = machine.RouteOf(target.LocalId),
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
    public async Task KillTerminalAsync(TerminalRef target)
    {
        ArgumentNullException.ThrowIfNull(target);
        Task<JsonElement> reply;
        lock (gate)
        {
            CheckConnected();
            if (!SupportsKill) throw new CoreException("This core does not support terminal.kill.");
            reply = SendMutation("terminal.kill", new { terminal = RequireTerminalMachine(target).RouteOf(target.LocalId) });
        }
        try
        {
            if ((await reply.ConfigureAwait(false)).TryGetProperty("error", out _))
                throw new CoreException("herdr-core refused terminal.kill. Check the program's state.");
        }
        catch (OperationCanceledException) { throw new CoreException("Connection closed before terminal.kill was confirmed."); }
    }

    internal ITerminalAttachment Attach(TerminalRef target, TerminalSize size, ITerminalOutput output)
    {
        lock (gate)
        {
            if (Stopping) return RejectedAttachment.Disconnected;
            var card = directory.FindBackstage(target);
            if (card == null && !directory.Contains(target, AttachmentRole.Workspace))
                return directory.OfflineSessions.Contains(target) || droppedRoutes.ContainsKey(target)
                    ? RejectedAttachment.Offline : RejectedAttachment.Unavailable;

            var machine = AvailableMachine(target.MachineId);
            if (machine == null || card != null && AvailableMachine(card.Origin.Id) == null) return RejectedAttachment.Offline;
            var role = card == null ? AttachmentRole.Workspace : AttachmentRole.Auxiliary;
            if (Occupied(target, role)) return RejectedAttachment.Occupied;
            return StartAttachment(target, size, output, role, machine, card?.Origin.Id);
        }
    }

    bool Occupied(TerminalRef target, AttachmentRole role) =>
        attachments.Exists(a => a.Target == target || role == AttachmentRole.Auxiliary && a.Role == role);

    // Validate the route, claim the slot and enqueue the request under one gate.
    AttachmentLease StartAttachment(TerminalRef target, TerminalSize size, ITerminalOutput output,
        AttachmentRole role, Machine machine, string? originId)
    {
        int id = NextActionId();
        var lease = new AttachmentLease(this, gate, id, target, machine.AddressOf(target.LocalId), output, role, originId);
        attachments.Add(lease);
        if (role == AttachmentRole.Auxiliary && ledger.Watch(null)) WatchChanged();
        ArmDeadline(lease, detach: false);
        Enqueue(new(0, Kind.Data, Wire.Request(id, "terminal.attach", new {
            terminal = machine.RouteOf(target.LocalId), rows = size.Rows, cols = size.Columns, history = 2000, observe = false
        })));
        return lease;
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
    internal void Send(AttachmentLease lease, Kind kind, ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            if (!attachments.Contains(lease) || lease.IsEnding || Stopping) return;
            if (!FitsOrRetire(lease, bytes.Length)) return;
            Queue(lease.Writes, new(0, kind, bytes.ToArray()));
        }
    }

    // Under gate: only live DATA earns credit. The exit flush runs after wire CLOSE.
    internal void Credit(AttachmentLease lease, Frame frame)
    {
        if (!lease.IsEnding && !Stopping && FitsOrRetire(lease, sizeof(uint))) Queue(lease.Writes, Wire.Credit(frame));
    }

    bool FitsOrRetire(AttachmentLease lease, int size)
    {
        if (lease.Writes.Fits(size)) return true;
        lease.Writes.Clear();
        BeginDetach(lease, new(AttachmentEndKind.Disconnected, "Output to the terminal backed up. Reselect it to reconnect."));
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
                    AttachmentLease? next = null;
                    foreach (var a in attachments)
                        if (a.Channel != 0 && a.Writes.NextOrder < (next?.Writes.NextOrder ?? control.NextOrder)) next = a;
                    if (next != null)
                    {
                        f = next.TakeWrite();
                        // Keep pre-detach input ordered, but don't grant more output after detach.
                        if (f.Kind == Kind.Credit && next.IsEnding) continue;
                    }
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
            // Closing can still need the pipe for other channels' acknowledgements.
            // Only our own cancellation is graceful; peer loss interrupts exit drains.
            lock (gate) end = closing && stop.IsCancellationRequested && fault == null ? new(EndKind.Detached, "Viewer closed; no program exit confirmed.") :
                new(EndKind.Disconnected, fault ?? (ex is CoreException ? ex.Message : "Connection lost or invalid stream. Check the core and reconnect; no program exit confirmed."));
        }
        List<Task> renderers = [];
        lock (gate)
        {
            finished = true;
            machineWatch?.Stop();
            foreach (var call in mutations.Values) call.Reply.SetCanceled();
            mutations.Clear();
            var attachmentEnd = end.Kind == EndKind.Disconnected
                ? new AttachmentEnd(AttachmentEndKind.Disconnected, end.Message)
                : new AttachmentEnd(AttachmentEndKind.Detached, null);
            foreach (var lease in attachments)
            {
                ClearDeadline(lease);
                if (lease.SealTransport(attachmentEnd) is { } renderer) renderers.Add(renderer);
            }
            writable.Writer.TryComplete(); stop.Cancel();
        }
        // Async pipe operations observe stop. Join first; disposing a duplex BufferedStream
        // after closing its underlying PipeStream can throw while forwarding Flush.
        try { await Task.WhenAll(r, w).ConfigureAwait(false); } catch { /* end above is authoritative */ }
        DisposePipe();
        Action? flush;
        lock (gate)
        {
            control.Clear();
            foreach (var lease in attachments.ToArray()) lease.CompleteAndReleaseIfReady();
            directory = new([], []);
            ledger.Close();
            catalogEnd = fault ?? end.Message;
            flush = CaptureCatalog();
        }
        try
        {
            flush?.Invoke(); // Includes any last unwatch queued by shutdown.
            if (fault != null) end = new(EndKind.Disconnected, fault);
            if (end.Kind == EndKind.Disconnected) CatalogChanged?.Invoke();
        }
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
                        if (catalogChanged) NotifyCatalogChanged();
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
                if (catalog.Consume(f.Bytes, ObserveCatalog)) NotifyCatalogChanged();
                lock (gate) if (!Stopping && f.Bytes.Length != 0)
                {
                    Enqueue(Wire.Credit(f));
                    machineWatch?.Consumed(catalog.Sequence, catalog.HasHolds);
                }
                continue;
            }

            AttachmentEnd end;
            bool detached;
            Action? publish;
            lock (gate)
            {
                var lease = OnChannel(f.Channel) ?? throw new InvalidDataException("Unexpected stream channel.");
                if (f.Kind == Kind.Data)
                {
                    lease.ReceiveData(f);
                    continue;
                }
                if (f.Kind != Kind.Close) throw new InvalidDataException();
                ClearDeadline(lease);
                end = lease.ParseClose(f.Bytes);
                if (end.Kind == AttachmentEndKind.Exited) ledger.PaneExited(lease.Target);
                bool unwatch = !lease.IsEnding && ledger.Unwatch(lease.Target);
                publish = unwatch || end.Kind == AttachmentEndKind.Exited ? CaptureCatalog() : null;
                lease.EndWire(end);
                detached = closing && !PipeNeeded();
            }
            publish?.Invoke();
            if (detached) return new(EndKind.Detached, "Detached.");
            if (end.Kind == AttachmentEndKind.Exited) CatalogChanged?.Invoke();
        }
    }

    bool ObserveCatalog(CatalogChanges change, bool changed)
    {
        if (change.Kind == CatalogEventKind.Rename && !changed) return false;
        if (supportsCheckout && changed)
            foreach (var machineId in change.ActiveMachines()) checkoutNames.MarkExpiredForRefresh(machineId);
        // A later removal can settle a lost terminal that was already absent from the live list.
        if (changed || change.Kind is CatalogEventKind.Replacement or CatalogEventKind.Resync ||
            supportsTerminalGet && change.Kind == CatalogEventKind.Removal)
        {
            UpdateCatalog(change);
            return true;
        }
        lock (gate) return ledger.ObserveUnchanged(change.Target);
    }

    void AcceptMachines(JsonElement reply)
    {
        var previous = catalog.Routes;
        ulong requestedAt;
        lock (gate)
        {
            requestedAt = machineWatch?.RequestedAt ?? throw new InvalidDataException();
            catalog.Routes = MachineDirectory.ReadRoutes(Identity, Wire.Result(reply, MachineListId, "machine.list"));
        }
        if (machineWatch.PassivePoll) catalog.ExpireUnpairedRemovals(requestedAt);
        var current = previous.Machines.SequenceEqual(catalog.Routes.Machines) ? null : catalog.Routes.Machines.ToDictionary(m => m.Id);
        var changes = catalog.ConfirmMachines(previous, current, machinesConfirmedThrough, requestedAt);
        machinesConfirmedThrough = requestedAt;
        if (supportsDocuments && current != null) ReconcileLayouts(current);
        bool changed = current != null || changes.HasSettled;
        if (changed) UpdateCatalog(changes);
        lock (gate)
        {
            if (!Stopping) machineWatch.Confirmed(directory, catalog.HasHolds);
        }
        if (changed) NotifyCatalogChanged();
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

    AttachmentLease? OnChannel(uint channel)
    {
        if (channel != 0)
            foreach (var lease in attachments)
                if (lease.Channel == channel && !lease.WireClosed) return lease;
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
                lease.EndWire(new(AttachmentEndKind.Unavailable, "Core refused the attachment. Select a live program."));
                return false;
            }
            var ch = Wire.Channel(result);
            var machine = directory.FindMachine(lease.Target.MachineId);
            bool available = machine?.Available == true;
            var address = result.GetProperty("terminal").GetProperty("address").GetString();
            bool matches = address == lease.RequestAddress || machine != null && address == machine.AddressOf(lease.Target.LocalId);
            // A pinned grant can arrive after a drop. Validate it for CLOSE only;
            // the directory subscription must survive even when this was the sole viewer.
            if (ch == events || OnChannel(ch) != null || !matches || !available && !lease.IsEnding)
                throw new CoreException("Unexpected attach channel or terminal identity. Reconnect and reselect.");
            lease.Grant(ch, available, helloAuto && Wire.Flag(result, "automatic_input"));
            if (lease.IsEnding)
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
    internal void Release(AttachmentLease lease)
    {
        ClearDeadline(lease);
        attachments.Remove(lease);
        // A timed-out slot was reserved only to protect a surviving viewer.
        if (Stopping || PipeNeeded()) return;
        if (attachments.Find(a => a.Deadline == null && !a.WireClosed)?.Retirement is { } stranded)
        {
            fault ??= stranded.Message;
            stop.Cancel();
        }
    }

    static void ClearDeadline(AttachmentLease lease) { lease.Deadline?.Dispose(); lease.Deadline = null; }
    void ArmDeadline(AttachmentLease lease, bool detach)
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
                // Record the timeout before cancelling the pipe: even a crossing CLOSE
                // cannot replace it. Keep an uncertain slot while a sibling needs it.
                if (lease.Channel == 0) lease.Writes.Clear();
                lease.Retire(closing ? new(AttachmentEndKind.Detached, null) : new(AttachmentEndKind.Disconnected, message));
                if (!PipeNeeded())
                {
                    if (!closing) fault = message;
                    stop.Cancel();
                }
            }
        }, null, TimeSpan.FromSeconds(detach ? 2 : 10), Timeout.InfiniteTimeSpan);
    }

    internal bool BeginDetach(AttachmentLease lease, AttachmentEnd? cause = null, bool publishingCatalog = false)
    {
        if (finished) return false;
        // Cancellation can precede SealTransport. Revoke callbacks synchronously
        // even in that gap; the transport already owns the result and the pipe.
        if (stop.IsCancellationRequested) return lease.TryBeginDetach(null);
        if (!lease.TryBeginDetach(cause)) return false;
        if (ledger.Unwatch(lease.Target) && !publishingCatalog) WatchChanged();
        ArmDeadline(lease, detach: true);
        if (lease.Channel == 0) lease.Writes.Clear(); // do not send any pre-grant input
        else Queue(lease.Writes, new(lease.Channel, Kind.Close, []));
        return true;
    }

    internal ValueTask Detach(AttachmentLease lease)
    {
        lock (gate) if (attachments.Contains(lease)) BeginDetach(lease);
        return new(lease.Completion);
    }

    // Pending grants need the pipe during normal operation, but never delay shutdown.
    bool PipeNeeded() =>
        attachments.Exists(a => !a.WireClosed && a.Retirement == null && (!closing || a.Channel != 0));

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (!closing && !finished)
            {
                closing = true;
                machineWatch?.Stop();
                foreach (var lease in attachments) BeginDetach(lease);
                if (!PipeNeeded()) stop.Cancel();
            }
        }
        return new(Completion);
    }
}
