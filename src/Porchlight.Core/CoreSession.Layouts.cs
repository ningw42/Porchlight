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
        public ulong Version;
        public int RequestId;
        public bool NeedsSave, ReadRequested;
        public LayoutFailure? Failure;
        public string? Warning => Failure switch {
            LayoutFailure.UnsupportedSchema => $"{Machine.DisplayName}: space layout uses an unsupported version. Update Porchlight to save changes.",
            LayoutFailure.CannotSave => $"{Machine.DisplayName}: tab order can't be saved.",
            _ => null
        };
    }
    readonly Dictionary<string, LayoutSlot> slots = [];
    readonly Dictionary<int, (LayoutSlot Slot, bool Write)> documentRequests = [];
    bool supportsLayoutWrites;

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
            args["version"] = slot.Version;
            args["value"] = slot.Document!.Value;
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
            if (result is { } ack && Wire.Number(ack, "version") is { } next && next == slot.Version + 1)
                slot.Version = next; // The in-memory document can already include more tabs.
            else if (reply.TryGetProperty("error", out var error) && error.TryGetProperty("data", out var data) &&
                Wire.Text(data, "kind") == "conflict")
                slot.ReadRequested = true;
            else BlockWrites(slot);
        }
        else if (result is { } read)
        {
            JsonElement value = read.ValueKind == JsonValueKind.Object && read.TryGetProperty("value", out var v) ? v : default;
            var version = Wire.Number(read, "version");
            var document = LayoutDocument.Open(value, version, out slot.Failure);
            slot.Projection = document?.Projection ?? new();
            slot.Document = supportsLayoutWrites && slot.Failure == null ? document : null;
            slot.Version = version.GetValueOrDefault();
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

    void PublishCatalog()
    {
        UpdateCatalog();
        CatalogChanged?.Invoke();
    }

    void UpdateCatalog(CatalogEvent change = default)
    {
        var layouts = slots.Values.Where(s => s.Projection != null).ToDictionary(s => s.Machine.Id, s => s.Projection!);
        var warnings = string.Join(Environment.NewLine, slots.Values.Select(s => s.Warning).OfType<string>());
        MachineDirectory Project() => catalog.Directory(machines, supportsDocuments ? layouts : null,
            supportsCheckout ? checkoutNames.Lookup : null, warnings.Length == 0 ? null : warnings);
        var next = Project();
        bool changed = false;
        foreach (var slot in slots.Values)
        {
            if (slot.Document != null && slot.Document.AppendUnplaced(next.On(slot.Machine)))
                slot.NeedsSave = changed = true;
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
