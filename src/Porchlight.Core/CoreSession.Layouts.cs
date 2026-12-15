using System.Text.Json;

namespace Porchlight.Core;

public sealed partial class CoreSession
{
    // Reader-owned after negotiation. Only one get OR set is outstanding per machine.
    sealed class LayoutSlot(Machine machine)
    {
        public readonly Machine Machine = machine;
        public SpaceLayout? Projection;
        public LayoutDocument? Document;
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
    readonly Dictionary<int, (LayoutSlot Slot, string LocalId)> terminalRequests = [];
    bool supportsLayoutWrites, supportsTerminalGet;

    void RefreshDocuments()
    {
        foreach (var machine in machines)
            if (machine.Available) RequestDocument(machine);
    }

    void RequestDocument(Machine machine)
    {
        if (!slots.TryGetValue(machine.Id, out var slot)) slots.Add(machine.Id, slot = new(machine));
        slot.ReadRequested = true;
        PumpDocument(slot);
    }

    void RetireLayout(Machine machine)
    {
        if (slots.Remove(machine.Id, out var slot)) documentRequests.Remove(slot.RequestId);
    }

    bool Stopping { get { lock (gate) return closing || finished || stop.IsCancellationRequested; } }

    void EnqueueMetadata(Frame frame)
    {
        lock (gate) if (!closing && !finished && !stop.IsCancellationRequested) Enqueue(frame);
    }

    void PumpDocument(LayoutSlot slot)
    {
        if (slot.RequestId != 0 || !slot.ReadRequested && !slot.NeedsSave) return;
        var args = new Dictionary<string, object> { ["name"] = LayoutDocument.Name };
        if (!slot.Machine.IsLocal) args["on"] = slot.Machine.Id;
        // Refresh first: the returned document, not a stale local copy, is the base for any appends.
        bool write = !slot.ReadRequested;
        if (write)
        {
            args["version"] = slot.Document!.Version;
            args["value"] = slot.Document.Value;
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
            if (reply.TryGetProperty("error", out var error) && error.TryGetProperty("data", out var data) &&
                Wire.Text(data, "kind") == "conflict")
                slot.ReadRequested = true;
            else if (result is not { } ack || !slot.Document!.Acknowledge(ack)) BlockWrites(slot);
            else if (!slot.NeedsSave) slot.ConfirmedDead.Clear(); // No unsaved prunes left to replay.
        }
        else if (result is { } read)
        {
            var document = LayoutDocument.Open(read, out slot.Failure);
            slot.Projection = document?.Projection ?? new();
            slot.Retained.Clear();
            slot.ConfirmedDead.IntersectWith(slot.Projection.LocalIds);
            slot.Document = supportsLayoutWrites && slot.Failure == null ? document : null;
            slot.NeedsSave = false;
        }
        else
        {
            if (!slot.ReadRequested) slot.Projection ??= new(); // Release startup without discarding a previous projection.
            BlockWrites(slot);
        }
        if (supportsCheckout) checkoutNames.MarkRouteChanged(slot.Machine.RouteAlias);
        PublishCatalog();
    }

    static void BlockWrites(LayoutSlot slot)
    {
        slot.Failure = LayoutFailure.CannotSave;
        slot.Document = null;
        slot.NeedsSave = false;
    }

    void ProbeMissing(LayoutSlot slot, string? launching)
    {
        var machine = slot.Machine;
        // Bound bursts from long-offline layouts without tying up other machines' probes.
        var pending = terminalRequests.Values.Where(r => r.Slot.Machine.Id == machine.Id).Select(r => r.LocalId).ToHashSet();
        foreach (var localId in slot.Document!.Projection.LocalIds)
        {
            if (pending.Count >= 16) break;
            var address = machine.AddressOf(localId);
            if (address == launching || slot.Retained.Contains(localId) || catalog.IsLive(address) || !pending.Add(localId)) continue;
            int id = NextMetadataId();
            terminalRequests.Add(id, (slot, localId));
            var terminal = machine.IsLocal ? localId : $"{machine.Id}/{localId}";
            EnqueueMetadata(new(0, Kind.Data, Wire.Request(id, "terminal.get", new { terminal })));
        }
    }

    bool AcceptTerminal(int id, JsonElement reply)
    {
        if (!terminalRequests.Remove(id, out var request)) return false;
        if (Stopping) return true;
        var (slot, localId) = request;
        var result = ActionResult(reply);
        bool ended = result is { } record ? Wire.Text(record, "reason") is "exited" or "killed" :
            reply.GetProperty("error").TryGetProperty("data", out var data) && Wire.Text(data, "kind") == "not_found";
        var address = slot.Machine.AddressOf(localId);
        if (!slots.TryGetValue(slot.Machine.Id, out var current) || current.Document == null) return true;
        var launching = AwaitingPlacement(current.Machine);
        if (current == slot && !catalog.IsLive(address) && address != launching)
        {
            if (ended)
            {
                slot.ConfirmedDead.Add(localId);
                PublishCatalog();
                return true;
            }
            slot.Retained.Add(localId);
        }
        // A retired route's request held the same machine/id pair until this reply.
        ProbeMissing(current, launching);
        return true;
    }

    void PublishCatalog()
    {
        UpdateCatalog();
        CatalogChanged?.Invoke();
    }

    void UpdateCatalog(CatalogEvent change = default)
    {
        var layouts = slots.Values.Where(s => s.Projection != null).ToDictionary(s => s.Machine.Id, s => s.Projection!);
        var warnings = supportsLayoutWrites ? string.Join(Environment.NewLine, slots.Values.Select(s => s.Warning).OfType<string>()) : "";
        MachineDirectory Project() => catalog.Directory(machines, supportsDocuments ? layouts : null,
            supportsCheckout ? checkoutNames.Lookup : null, warnings.Length == 0 ? null : warnings);
        var next = Project();
        bool changed = false;
        foreach (var slot in slots.Values)
        {
            if (Stopping) break;
            if (slot.Document is { } doc)
            {
                bool edited = doc.AppendUnplaced(next.On(slot.Machine));
                if (supportsTerminalGet)
                {
                    if (change.Address is { } address && LiveTerminal.AliasOf(address) == slot.Machine.RouteAlias)
                        slot.Retained.Clear();
                    var launching = AwaitingPlacement(slot.Machine);
                    slot.ConfirmedDead.RemoveWhere(id => catalog.IsLive(slot.Machine.AddressOf(id)) || slot.Machine.AddressOf(id) == launching);
                    edited |= doc.Prune(slot.ConfirmedDead);
                    ProbeMissing(slot, launching);
                }
                if (edited) slot.NeedsSave = changed = true;
            }
            PumpDocument(slot);
        }
        if (changed) next = Project();
        lock (gate)
        {
            directory = next;
            selectedExit?.ObservePlacement(next);
            ledger.Publish(next, change);
        }
        if (supportsCheckout) checkoutNames.FinishProjection(NextMetadataId, EnqueueMetadata);
    }
}
