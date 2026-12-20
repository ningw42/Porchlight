using System.Text.Json;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

public sealed partial class CoreSession
{
    // Reader-owned after negotiation. Only one get OR set is outstanding per machine.
    sealed class LayoutSlot(Machine machine, bool supportsWrites)
    {
        public Machine Machine = machine;
        public SpaceLayout? Projection;
        public LayoutDocument? Layout;
        public LayoutDocument? Writable => supportsWrites && Failure == null ? Layout : null;
        public int RequestId;
        public bool NeedsSave, ReadRequested;
        public LayoutFailure? Failure;
        public readonly HashSet<string> ConfirmedDead = [], Retained = [];
        public string? Warning => Failure switch {
            LayoutFailure.UnsupportedSchema => $"{Machine.DisplayName}: space layout uses an unsupported version. Update Porchlight to save changes.",
            LayoutFailure.CannotSave => $"{Machine.DisplayName}: tab order can't be saved.",
            _ => null
        };
    }
    readonly Dictionary<string, LayoutSlot> slots = [];
    readonly Dictionary<int, (LayoutSlot Slot, bool Write)> documentRequests = [];
    // An obsolete probe still owns its wire slot until the reply arrives.
    sealed record TerminalProbe(LayoutSlot Slot, string LocalId)
    {
        public TerminalRef Target { get; } = new(Slot.Machine.Id, LocalId);
        public bool Stale;
    }
    readonly Dictionary<int, TerminalProbe> terminalRequests = [];
    (TerminalRef Target, Task Completion)? pendingPlacement;
    bool supportsLayoutWrites, supportsTerminalGet;

    void RefreshDocuments()
    {
        foreach (var machine in catalog.Routes.Machines)
            if (machine.Available) RequestDocument(machine);
    }

    void RequestDocument(Machine machine)
    {
        if (!slots.TryGetValue(machine.Id, out var slot)) slots.Add(machine.Id, slot = new(machine, supportsLayoutWrites));
        slot.ReadRequested = true;
        PumpDocument(slot);
    }

    void ReconcileLayouts(IReadOnlyDictionary<string, Machine> current)
    {
        foreach (var (id, slot) in slots)
        {
            if (current.GetValueOrDefault(id) is { Available: true } machine) slot.Machine = machine;
            else
            {
                slots.Remove(id);
                documentRequests.Remove(slot.RequestId);
            }
        }
        foreach (var machine in catalog.Routes.Machines)
            if (machine.Available && !slots.ContainsKey(machine.Id)) RequestDocument(machine);
    }

    void EnqueueMetadata(Frame frame)
    {
        lock (gate) if (!Stopping) Enqueue(frame);
    }

    void PumpDocument(LayoutSlot slot)
    {
        if (slot.RequestId != 0 || !slot.ReadRequested && !slot.NeedsSave) return;
        var args = new Dictionary<string, object> { ["name"] = LayoutDocument.Name };
        if (!slot.Machine.IsLocal) args["on"] = slot.Machine.Id;
        // Refresh first: replay edits on the winning document, not a stale local copy.
        bool write = !slot.ReadRequested;
        if (write)
        {
            args["version"] = slot.Writable!.Version;
            args["value"] = slot.Writable.Value;
            slot.NeedsSave = false;
        }
        else slot.ReadRequested = false;
        slot.RequestId = NextMetadataId();
        documentRequests.Add(slot.RequestId, (slot, write));
        EnqueueMetadata(new(0, Kind.Data, Wire.Request(slot.RequestId, write ? "doc.set" : "doc.get", args)));
    }

    void AcceptDocument(int id, JsonElement reply)
    {
        if (!documentRequests.Remove(id, out var request)) return; // A retired route never owns its successor's layout.
        var slot = request.Slot;
        slot.RequestId = 0;
        var result = ActionResult(reply);
        if (request.Write)
        {
            if (ErrorKind(reply) == "conflict") slot.ReadRequested = true;
            else if (result is not { } ack || !slot.Writable!.Acknowledge(ack)) BlockWrites(slot);
            else if (!slot.NeedsSave) slot.ConfirmedDead.Clear(); // No unsaved prunes left to replay.
        }
        else if (result is { } read)
        {
            var document = LayoutDocument.Open(read, out slot.Failure);
            slot.Projection = document?.Projection ?? new();
            slot.Retained.Clear();
            slot.ConfirmedDead.IntersectWith(slot.Projection.LocalIds);
            slot.Layout = document;
            slot.NeedsSave = false;
        }
        else
        {
            if (!slot.ReadRequested) slot.Projection ??= new(); // Release startup without discarding a previous projection.
            BlockWrites(slot);
        }
        if (supportsCheckout) checkoutNames.MarkExpiredForRefresh(slot.Machine.Id);
        PublishCatalog();
    }

    static void BlockWrites(LayoutSlot slot)
    {
        slot.Failure = LayoutFailure.CannotSave;
        slot.NeedsSave = false;
    }

    // Under gate, before releasing the launch reply: the next frame can already place this ID.
    void ProtectPendingPlacement(JsonElement run)
    {
        if (supportsTerminalGet && supportsLayoutWrites && creation is { } launch &&
            Wire.Text(run, "address") is { } address && LiveTerminal.IsAddress(address))
            pendingPlacement = (new(launch.MachineId, LiveTerminal.LocalIdOf(address)), launch.Task);
    }

    // A placement timeout may be the last activity on this pipe. Resume checks on the
    // reader without cancelling or replacing its outstanding frame read.
    async Task ResumeProbesAfterLaunchAsync(Task read)
    {
        if (pendingPlacement is not { } pending ||
            await Task.WhenAny(pending.Completion, read).ConfigureAwait(false) != pending.Completion) return;
        pendingPlacement = null;
        if (slots.TryGetValue(pending.Target.MachineId, out var slot) && slot.Writable != null)
            ProbeMissing(slot);
    }

    bool IsLiveOrLaunching(Machine machine, string localId)
    {
        var target = new TerminalRef(machine.Id, localId);
        return catalog.IsLive(target) || pendingPlacement?.Target == target;
    }

    bool NeedsProbe(LayoutSlot slot, string localId) =>
        !slot.Retained.Contains(localId) && !IsLiveOrLaunching(slot.Machine, localId);

    void ProbeMissing(LayoutSlot slot)
    {
        lock (gate) if (Stopping) return;
        var machine = slot.Machine;
        // Bound bursts from long-offline layouts without tying up other machines' probes.
        var pending = terminalRequests.Values.Where(r => r.Slot.Machine.Id == machine.Id).Select(r => r.LocalId).ToHashSet();
        foreach (var localId in slot.Writable!.Projection.LocalIds)
        {
            if (pending.Count >= 16) break;
            if (!NeedsProbe(slot, localId) || !pending.Add(localId)) continue;
            int id = NextMetadataId();
            terminalRequests.Add(id, new(slot, localId));
            EnqueueMetadata(new(0, Kind.Data, Wire.Request(id, "terminal.get", new { terminal = machine.RouteOf(localId) })));
        }
    }

    bool AcceptTerminal(int id, JsonElement reply)
    {
        if (!terminalRequests.Remove(id, out var request)) return false;
        lock (gate) if (Stopping) return true;
        var (slot, localId) = request;
        var result = ActionResult(reply);
        bool ended = result is { } record ? Wire.Text(record, "reason") is "exited" or "killed" : ErrorKind(reply) == "not_found";
        if (!slots.TryGetValue(slot.Machine.Id, out var current) || current.Writable == null) return true;
        if (current == slot && !request.Stale && !IsLiveOrLaunching(slot.Machine, localId))
        {
            if (ended)
            {
                slot.ConfirmedDead.Add(localId);
                PublishCatalog();
                return true;
            }
            slot.Retained.Add(localId);
            // A recovering tab settles an empty space without changing the saved document.
            if (directory.PendingPrunes.Any(p => p.MachineId == slot.Machine.Id && current.Writable.SavedTabs(p.SpaceId).Contains(localId)))
            {
                PublishCatalog();
                return true;
            }
        }
        // A retired route's request held the same machine/id pair until this reply.
        ProbeMissing(current);
        return true;
    }

    void PublishCatalog()
    {
        UpdateCatalog();
        NotifyReaderChanges();
    }

    void UpdateCatalog(CatalogChanges change = default)
    {
        if (supportsTerminalGet)
        {
            foreach (var probe in terminalRequests.Values)
                if (change.IsSnapshot || change.BreaksContinuity(probe.Target)) probe.Stale = true;
            // A confirmed removal can follow holder_lost long after the mirror disappeared.
            foreach (var machineId in change.IsSnapshot ? slots.Keys : change.ActiveMachines())
                slots.GetValueOrDefault(machineId)?.Retained.Clear();
        }
        var layouts = slots.Values.Where(s => s.Projection != null).ToDictionary(s => s.Machine.Id, s => s.Projection!);
        var warnings = supportsLayoutWrites ? string.Join(Environment.NewLine, slots.Values.Select(s => s.Warning).OfType<string>()) : "";
        var pendingPrunes = new HashSet<(string MachineId, string SpaceId)>();
        MachineDirectory Project() => catalog.Directory(supportsDocuments ? layouts : null,
            supportsCheckout ? checkoutNames.Lookup : null, warnings.Length == 0 ? null : warnings, pendingPrunes);
        var next = Project();
        bool changed = false;
        foreach (var slot in slots.Values)
        {
            lock (gate) if (Stopping) break;
            bool IsChild(string id) => catalog.IsChild(new(slot.Machine.Id, id));
            if (slot.Writable is { } doc)
            {
                bool edited = doc.AppendUnplaced(next.On(slot.Machine), slot.Machine.IsLocal);
                if (supportsTerminalGet) slot.ConfirmedDead.RemoveWhere(id => IsLiveOrLaunching(slot.Machine, id));
                // Known descendants are never tabs, even without terminal.get.
                edited |= doc.Prune(id => slot.ConfirmedDead.Contains(id) || IsChild(id), supportsTerminalGet);
                if (supportsTerminalGet) ProbeMissing(slot);
                if (edited) slot.NeedsSave = changed = true;
            }
            else if (slot.Layout != null) changed |= slot.Layout.Prune(IsChild, pruneAlreadyEmpty: false);
            PumpDocument(slot);
        }
        if (changed) next = Project();
        if (supportsTerminalGet)
        {
            foreach (var slot in slots.Values)
            {
                if (slot.Writable is not { } doc) continue;
                var machine = slot.Machine;
                var occupied = next.On(machine).Select(t => t.Space.Id).ToHashSet();
                foreach (var id in doc.Projection.OrderedIds)
                    if (!occupied.Contains(id) && doc.SavedTabs(id).All(tab => NeedsProbe(slot, tab)))
                        pendingPrunes.Add((machine.Id, id));
            }
        }
        lock (gate)
        {
            if (directory.Machines != next.Machines) RememberDroppedRoutes(next);
            // A resync can restore a session under a new origin without a roster change.
            if (droppedRoutes.Count != 0)
            {
                foreach (var pane in next.Terminals) droppedRoutes.Remove(pane.Target);
                foreach (var card in next.Backstage) droppedRoutes.Remove(card.Target);
            }
            var previous = directory;
            directory = next;
            awaitingPublication = catalogSubscriber != null;
            // Track the displayed selection independently of the cached leases.
            if (selectedExit != null)
            {
                if (Disowned(selectedExit.Target)) selectedExit.RevokePlacement();
                else selectedExit.ObservePlacement(directory);
            }
            foreach (var lease in attachments)
            {
                // A resync may move a live card under a different root without changing its stream.
                if (lease.IsBackstage && directory.FindBackstage(lease.Target) is { } card)
                {
                    lease.OriginId = card.Origin.Id;
                    continue;
                }
                if (!directory.IsAvailable(lease.Target.MachineId) || lease.OriginId != null &&
                    (!directory.IsAvailable(lease.OriginId) || directory.OfflineSessions.Contains(lease.Target)))
                    BeginDetach(lease, publishingCatalog: true);
                else if (lease.IsBackstage ? catalog.IsLive(lease.Target) : Disowned(lease.Target))
                    BeginDetach(lease, new(AttachmentEndKind.Unavailable, "Detached."), publishingCatalog: true);
            }
            ledger.Publish(next, change);
            CaptureReaderUpdate(previous);
        }
        if (supportsCheckout) checkoutNames.FinishProjection(NextMetadataId, EnqueueMetadata);
    }

    // A stale snapshot can still name sessions hidden by a route drop, including
    // local children whose parent link was severed on remote reassignment.
    readonly Dictionary<TerminalRef, string> droppedRoutes = [];
    void RememberDroppedRoutes(MachineDirectory next)
    {
        foreach (var (target, origin) in droppedRoutes)
            if (next.IsAvailable(target.MachineId) && next.IsAvailable(origin)) droppedRoutes.Remove(target);
        foreach (var pane in directory.Terminals)
            if (!next.IsAvailable(pane.Target.MachineId)) droppedRoutes[pane.Target] = pane.Target.MachineId;
        foreach (var card in directory.Backstage)
            if (!next.IsAvailable(card.Target.MachineId) || !next.IsAvailable(card.Origin.Id)) droppedRoutes[card.Target] = card.Origin.Id;
    }

    // Reader under gate. A still-live tab losing ownership isn't an exit, even after an accepted kill.
    bool Disowned(TerminalRef target) => catalog.IsLive(target) && !directory.ContainsRoot(target);
}
