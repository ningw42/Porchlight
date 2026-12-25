using System.Text.Json;
using System.Threading.Channels;

namespace Porchlight.Multiplexer.HerdrCore;

internal enum EndKind { Detached, Disconnected }
internal sealed record SessionEnd(EndKind Kind, string Message);

/// One existing pipe and catalog, with one lease per visited workspace terminal and one auxiliary slot.
/// Connection loss, unlike the end of a terminal stream, requires a new session.
internal sealed partial class CoreSession : IAsyncDisposable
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
    readonly Queue<Frame> earlyEventFrames = new();
    string? fault;
    bool helloAuto, closing, finished;
    bool Stopping => closing || finished || stop.IsCancellationRequested; // Under gate.
    const int MachineListId = 4;
    Machine localMachine = null!;
    MachineDirectory directory = new([], []);
    readonly TimeProvider time;
    MachineWatch? machineWatch;
    bool supportsDocuments, supportsCheckout, supportsLabel, supportsCreate, supportsKill, supportsReconnect;
    ulong machinesConfirmedThrough;
    // Odd IDs are unique user actions, allocated under gate.
    // Even IDs >= 6 remain reader-owned metadata requests.
    int nextActionId = 3, nextMetadataId = 6;
    int NextActionId() { int id = nextActionId; nextActionId = checked(id + 2); return id; }
    // One pending run, one kill, and one reconnect per machine, independent of attachments.
    sealed record Mutation(string Method, MachineId? ReconnectTarget, TaskCompletionSource<JsonElement> Reply);
    readonly Dictionary<int, Mutation> mutations = [];
    readonly CheckoutNames checkoutNames;
    int NextMetadataId() { int id = nextMetadataId; nextMetadataId = checked(id + 2); return id; }
    public MachineDirectory Directory { get { lock (gate) return directory; } }
    readonly AgentLedger ledger;

    // Capture under gate, including the first read. Only immutable inputs cross to the publisher;
    // projection and observer callbacks run outside the gate.
    internal sealed record CatalogState(MachineDirectory Directory, IReadOnlyList<Agent> Agents, bool CanCreate, bool CanKill,
        string? EndMessage, IReadOnlyList<TerminalRef> Disowned);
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
    Action? CaptureCatalog(MachineDirectory? previous = null)
    {
        if (catalogSubscriber is not { } capture) return null;
        if (catalogEnd != null) catalogSubscriber = null;
        // Only a directory transition can lose ownership. Subsequent watch and timer
        // captures of the same directory must not repeat this evidence.
        TerminalRef[] disowned = previous == null ? [] : previous.Terminals.Select(t => t.Target)
            .Except(directory.Terminals.Select(t => t.Target).Concat(directory.Backstage.Select(t => t.Target)))
            .Where(t => directory.IsAvailable(t.MachineId) && catalog.IsLive(t)).ToArray();
        return capture(new(directory, ledger.Agents(directory), supportsCreate, supportsKill, catalogEnd, disowned));
    }

    // Reader only. Capture each transition under gate, but run the publishers in
    // order outside it once the whole frame has been consumed.
    readonly Queue<Action> readerPublications = new();
    void CaptureReaderUpdate(MachineDirectory? previous = null)
    {
        if (CaptureCatalog(previous) is { } publish) readerPublications.Enqueue(publish);
    }

    void FlushReaderPublications()
    {
        while (readerPublications.TryDequeue(out var publish)) publish();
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

    void PublishAgentUpdate()
    {
        Action? publish;
        lock (gate) publish = CaptureCatalog();
        publish?.Invoke();
    }

    internal void Watch(TerminalRef? watched)
    {
        lock (gate)
        {
            if (Stopping) return;
            // A queued activation can outlive both CLOSE and the lease it was watching.
            bool eligible = watched != null && !attachments.Exists(a => a.IsBackstage && !a.IsEnding) &&
                attachments.Exists(a => !a.IsBackstage && a.Channel != 0 && !a.IsEnding && a.Target == watched);
            if (ledger.Watch(eligible ? watched : null)) WatchChanged();
        }
    }
    internal KeyValuePair<TerminalRef, AgentLedger.Arrival?>[] DrainAttention() { lock (gate) return ledger.Drain(); }
    /// The pipe is closed and the live catalog is empty. Render callbacks may still be running.
    public Task<SessionEnd> GatewayEnded => gatewayEnded.Task;
    /// Full teardown, including all attachment render workers.
    public Task<SessionEnd> Completion => ended.Task;

    CoreSession(Stream pipe, TimeProvider time)
    {
        this.pipe = pipe;
        reader = new BufferedStream(pipe, 16384);
        this.time = time;
        checkoutNames = new(time);
        ledger = new(settle => time.CreateTimer(_ => {
            lock (gate) if (closing || finished || !settle()) return;
            PublishAgentUpdate();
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
        _ = h.GetProperty("version").GetString(); // Required on the wire, but may be JSON null.
        localMachine = new(id, core.GetProperty("name").GetString() ?? "unnamed", "connected", IsLocal: true);
        helloAuto = Wire.Contains(h,"features","automatic_input");
        bool supportsMachineList = Wire.Contains(h, "methods", "machine.list");
        supportsReconnect = Wire.Contains(h, "methods", "machine.connect");
        supportsKill = Wire.Contains(h, "methods", "terminal.kill");
        supportsLabel = Wire.Contains(h, "methods", "terminal.label");
        supportsCreate = Wire.Contains(h, "methods", "terminal.run");
        supportsDocuments = Wire.Contains(h, "methods", "doc.get");
        supportsLayoutWrites = supportsDocuments && Wire.Contains(h, "methods", "doc.set");
        supportsTerminalGet = Wire.Contains(h, "methods", "terminal.get");
        supportsCheckout = supportsDocuments && Wire.Contains(h, "methods", "machine.exec");
        JsonElement? listing = null;
        if (supportsMachineList)
        {
            // Before subscribing, so this reply cannot race any stream traffic.
            await Wire.WriteAsync(pipe, MachineListRequest(), ct).ConfigureAwait(false);
            var reply = await Wire.ReadAsync(reader, ct).ConfigureAwait(false);
            if (reply.Channel != 0 || reply.Kind != Kind.Data) throw new InvalidDataException();
            listing = Wire.Result(reply.Bytes, MachineListId, "machine.list");
        }
        catalog.Routes = MachineDirectory.ReadRoutes(localMachine, listing);
        await Wire.WriteAsync(pipe, new(0, Kind.Data, Wire.Request(2, "events.subscribe", new { })), ct).ConfigureAwait(false);
        // Event stream (unlike attach) can beat the RPC result. Buffer at most its initial credit.
        int bytes = 0;
        Frame f;
        while ((f = await Wire.ReadAsync(reader, ct).ConfigureAwait(false)).Channel != 0)
        {
            if (f.Kind != Kind.Data || (bytes += f.Bytes.Length) > Wire.Window || earlyEventFrames.Count == 256) throw new InvalidDataException();
            earlyEventFrames.Enqueue(f);
        }
        if (f.Kind != Kind.Data) throw new InvalidDataException();
        var sub = Wire.Result(f.Bytes, 2, "events.subscribe");
        events = Wire.Channel(sub); catalog.Snapshot(sub);
        machinesConfirmedThrough = catalog.Sequence;
        if (supportsMachineList)
        {
            machineWatch = new(time, gate, () => { if (!Stopping) Enqueue(MachineListRequest()); });
            catalog.TerminalHeld += target => { lock (gate) ledger.Hold(target); };
            catalog.UnavailableAlias += machineWatch.ObserveAlias;
            catalog.Resynced += machineWatch.Missed;
        }
        if (supportsDocuments) RefreshDocuments(); // Queued until negotiation ends; covers snapshot and early events.
        if (earlyEventFrames.Any(e => e.Channel != events)) throw new InvalidDataException();
        UpdateCatalog(); // Bind the subscription baseline before the reader replays early events.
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

    // Under gate, the latest listing may already have retired a still-visible machine.
    Machine? AvailableMachine(string machineId) => catalog.Routes.FindById(machineId) is { Available: true } machine ? machine : null;

    Machine? TerminalMachine(TerminalRef target) =>
        directory.ContainsRoot(target) ? AvailableMachine(target.MachineId) : null;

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
    Task<JsonElement> SendMutation(string method, object args, MachineId? reconnectTarget = null)
    {
        if (mutations.Values.Any(m => m.Method == method && m.ReconnectTarget == reconnectTarget))
            throw new CoreException(reconnectTarget != null ? "That machine is already reconnecting."
                : $"A {method} request is already awaiting confirmation.");
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id = NextActionId();
        mutations.Add(id, new(method, reconnectTarget, reply));
        Enqueue(new(0, Kind.Data, Wire.Request(id, method, args)));
        return reply.Task;
    }

    internal async Task<ReconnectResult> ReconnectMachineAsync(MachineId machineId)
    {
        try
        {
            Task<JsonElement> reply;
            lock (gate)
            {
                if (Stopping) return new ReconnectResult.Disconnected();
                if (!supportsReconnect) return new ReconnectResult.Failed("This core does not support reconnecting machines.");
                var machine = catalog.Routes.FindById(machineId.Value);
                if (machine is not { IsLocal: false } || machineWatch == null)
                    return new ReconnectResult.Failed("That remote machine is no longer available.");
                if (machine.Available) return new ReconnectResult.Accepted();
                if (machine.State == "connecting" || machineWatch.ConfirmingDial(machineId))
                    return new ReconnectResult.Failed("That machine is already connecting.");
                reply = SendMutation("machine.connect", new { machine = machine.Name }, machineId);
                machineWatch.Refresh();
            }
            // The core takes an alias, not an ID. Detect reassignment, never retry against the new owner.
            var response = await reply.ConfigureAwait(false);
            return response.TryGetProperty("result", out var result) && Wire.Text(result, "id") == machineId.Value
                ? new ReconnectResult.Accepted()
                : new ReconnectResult.Failed("Could not confirm the reconnect request. Check the machine and try again.");
        }
        catch (CoreException ex) { return new ReconnectResult.Failed(ex.Message); }
        catch (OperationCanceledException) { return new ReconnectResult.Disconnected(); }
    }

    // Only the event stream changes the catalog. Keep the slot until the answer or disconnect.
    internal async Task<CloseResult> CloseTerminalAsync(TerminalRef? target)
    {
        try
        {
            Task<JsonElement> reply;
            lock (gate)
            {
                if (Stopping) return new CloseResult.Disconnected();
                if (!supportsKill) return new CloseResult.Failed("This core does not support terminal.kill.");
                if (target == null || TerminalMachine(target) is not { } machine)
                    return new CloseResult.Failed("That program or machine is no longer available. Select a live terminal on the intended machine.");
                reply = SendMutation("terminal.kill", new { terminal = machine.RouteOf(target.LocalId) });
            }
            return (await reply.ConfigureAwait(false)).TryGetProperty("error", out _)
                ? new CloseResult.Failed("herdr-core refused terminal.kill. Check the program's state.")
                : new CloseResult.Accepted();
        }
        catch (CoreException ex) { return new CloseResult.Failed(ex.Message); }
        catch (OperationCanceledException) { return new CloseResult.Disconnected(); }
    }

    internal ITerminalAttachment Attach(TerminalRef? target, TerminalSize size, ITerminalOutput output, TerminalDisplay? display)
    {
        lock (gate)
        {
            if (Stopping) return RejectedAttachment.Disconnected;
            if (target == null) return RejectedAttachment.Unavailable;
            var originId = directory.FindBackstage(target)?.Origin.Id;
            if (originId == null && !directory.ContainsRoot(target))
                return directory.OfflineSessions.Contains(target) || droppedRoutes.ContainsKey(target)
                    ? RejectedAttachment.Offline : RejectedAttachment.Unavailable;

            var machine = AvailableMachine(target.MachineId);
            if (machine == null || originId != null && AvailableMachine(originId) == null) return RejectedAttachment.Offline;
            if (attachments.Exists(a => a.Target == target || originId != null && a.IsBackstage))
                return RejectedAttachment.Occupied;

            int id = NextActionId();
            var lease = new AttachmentLease(this, gate, id, target, machine.AddressOf(target.LocalId), output, originId, display);
            attachments.Add(lease);
            if (lease.IsBackstage && ledger.Watch(null)) WatchChanged();
            ArmDeadline(lease, DeadlineKind.Attach);
            var args = new Dictionary<string, object>
            {
                ["terminal"] = machine.RouteOf(target.LocalId), ["rows"] = size.Rows, ["cols"] = size.Columns,
                ["history"] = 2000, ["observe"] = false
            };
            Wire.AddDisplay(args, display);
            Enqueue(new(0, Kind.Data, Wire.Request(id, "terminal.attach", args)));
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
            FlushReaderPublications(); // A malformed line can interrupt a frame after valid updates.
            flush?.Invoke(); // Includes any last unwatch queued by shutdown.
            if (fault != null) end = new(EndKind.Disconnected, fault);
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
        earlyEventFrames.Clear();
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
            if (!earlyEventFrames.TryDequeue(out var f))
            {
                var read = Wire.ReadAsync(reader, ct);
                await ResumeProbesAfterLaunchAsync(read).ConfigureAwait(false);
                f = await read.ConfigureAwait(false);
            }
            if (f.Channel == 0 && f.Kind == Kind.Data)
            {
                var reply = Wire.Parse(f.Bytes);
                int id = reply.GetProperty("id").GetInt32();
                switch (id)
                {
                    case >= 3 when (id & 1) != 0:
                        if (AcceptAction(id, reply)) PublishAgentUpdate();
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
                if (catalog.Consume(f.Bytes, ObserveCatalog)) FlushReaderPublications();
                lock (gate) if (!Stopping && f.Bytes.Length != 0)
                {
                    Enqueue(Wire.Credit(f));
                    machineWatch?.Consumed(catalog.Sequence, catalog.HasHolds);
                }
                continue;
            }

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
                var end = lease.ParseClose(f.Bytes, relayed: lease.Target.MachineId != localMachine.Id);
                if (end.Kind == AttachmentEndKind.Exited) ledger.PaneExited(lease.Target);
                bool unwatch = !lease.IsEnding && ledger.Unwatch(lease.Target);
                publish = unwatch || end.Kind == AttachmentEndKind.Exited ? CaptureCatalog() : null;
                lease.EndWire(end);
                detached = closing && !AttachmentsNeedPipe();
            }
            publish?.Invoke();
            if (detached) return new(EndKind.Detached, "Detached.");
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
        lock (gate)
        {
            if (!ledger.ObserveUnchanged(change.Target)) return false;
            CaptureReaderUpdate();
            return true;
        }
    }

    void AcceptMachines(JsonElement reply)
    {
        var previous = catalog.Routes;
        ulong requestedAt;
        lock (gate)
        {
            requestedAt = machineWatch?.RequestedAt ?? throw new InvalidDataException();
            catalog.Routes = MachineDirectory.ReadRoutes(localMachine, Wire.Result(reply, MachineListId, "machine.list"));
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
            if (!Stopping) machineWatch.Confirmed(directory, catalog.HasHolds, mutations.Values.Any(m => m.ReconnectTarget != null));
        }
        if (changed) FlushReaderPublications();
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
            if (mutations.TryGetValue(id, out var call))
            {
                // Keep malformed replies in the pending set for disconnect to settle.
                if (call.Method == "terminal.kill" && response is { ValueKind: not JsonValueKind.Object })
                    throw new InvalidDataException("Invalid terminal.kill result.");
                if (call.ReconnectTarget is { } target)
                {
                    MachineId? continuingDial = null;
                    if (response is { } view)
                    {
                        var returnedId = Wire.Text(view, "id");
                        if (!Machine.ValidId(returnedId) || Wire.Text(view, "state") is not { } state)
                            throw new InvalidDataException("Invalid machine.connect result.");
                        if (returnedId == target.Value && state == "connecting") continuingDial = target;
                    }
                    if (!Stopping) machineWatch!.Refresh(continuingDial);
                }
                mutations.Remove(id);
                if (call.Method == "terminal.run" && response is { } run) ProtectPendingPlacement(run);
                // Disposal can still be reading replies while waiting for attachment CLOSEs.
                if (Stopping) call.Reply.SetCanceled();
                else call.Reply.SetResult(reply);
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
            lease.Grant(ch, helloAuto && Wire.Flag(result, "automatic_input"));
            if (lease.IsEnding)
            {
                // Preserve an in-flight detach deadline. A grant after timeout has none.
                if (lease.Deadline == null) ArmDeadline(lease, DeadlineKind.Detach);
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
        DisconnectIfStranded();
    }

    // An offline relay can swallow CLOSE. Its reserved channel is not evidence
    // of gateway failure, even when only the catalog still needs the pipe.
    void DisconnectIfStranded()
    {
        if (Stopping || AttachmentsNeedPipe()) return;
        if (attachments.Find(a => a.GatewayTimeoutMessage != null)?.GatewayTimeoutMessage is { } message)
        {
            fault ??= message;
            stop.Cancel();
        }
    }

    enum DeadlineKind { Attach, Detach, OfflineRelayDetach }

    static void ClearDeadline(AttachmentLease lease)
    {
        lease.Deadline?.Dispose();
        lease.Deadline = null;
        lease.GatewayTimeoutMessage = null;
    }

    void ArmDeadline(AttachmentLease lease, DeadlineKind kind)
    {
        ClearDeadline(lease);
        bool detach = kind != DeadlineKind.Attach;
        ITimer? timer = null;
        lease.Deadline = timer = time.CreateTimer(_ => {
            lock (gate)
            {
                // Dispose does not retract a timer callback already waiting for gate.
                if (lease.Deadline != timer || finished || stop.IsCancellationRequested) return;
                ClearDeadline(lease);
                string message = detach ? "Detach was not confirmed. Reconnect; no program exit confirmed." : "Core did not answer terminal.attach. Reconnect and reselect.";
                // Record the timeout before cancelling the pipe: even a crossing CLOSE
                // cannot replace it. Only a wire response can free the slot.
                if (lease.Channel == 0) lease.Writes.Clear();
                if (closing)
                {
                    lease.Retire(new(AttachmentEndKind.Detached, null));
                    if (!AttachmentsNeedPipe()) stop.Cancel();
                    return;
                }
                if (kind != DeadlineKind.OfflineRelayDetach) lease.GatewayTimeoutMessage = message;
                lease.Retire(new(AttachmentEndKind.Disconnected, message));
                DisconnectIfStranded();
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
        bool offlineRelay = lease.Channel != 0 && !directory.IsAvailable(lease.Target.MachineId);
        ArmDeadline(lease, offlineRelay ? DeadlineKind.OfflineRelayDetach : DeadlineKind.Detach);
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
    bool AttachmentsNeedPipe() =>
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
                if (!AttachmentsNeedPipe()) stop.Cancel();
            }
        }
        return new(Completion);
    }
}
