using System.Text.Json;
using System.Text.Json.Nodes;

namespace Porchlight.Core;

internal enum LayoutFailure { CannotSave, UnsupportedSchema }

internal sealed class LayoutDocument
{
    public const string Name = "porchlight";
    public JsonObject Value { get; }
    public SpaceLayout Projection { get; } = new();
    // Keep the actual arrays so edits leave every other property on the original objects intact.
    readonly Dictionary<string, JsonArray> terminalsBySpace = new(StringComparer.Ordinal);

    LayoutDocument(JsonObject value) => Value = value;

    public static LayoutDocument? Open(JsonElement value, ulong? version, out LayoutFailure? failure)
    {
        failure = LayoutFailure.CannotSave;
        if (version == 0 && value.ValueKind == JsonValueKind.Null)
        {
            failure = null;
            return new(new JsonObject { ["schema"] = 1, ["spaces"] = new JsonArray() });
        }
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("schema", out var schema) ||
            schema.ValueKind != JsonValueKind.Number) return null;
        if (!schema.TryGetInt32(out var n) || n != 1)
        {
            // Integers outside Int32 are unsupported too; decimals and exponents are malformed.
            if (!schema.GetRawText().AsSpan().ContainsAny('.', 'e', 'E')) failure = LayoutFailure.UnsupportedSchema;
            return null;
        }
        var doc = new LayoutDocument(JsonObject.Create(value)!);
        try { if (!doc.IndexSpaces()) return null; }
        catch (ArgumentException) { return null; } // Duplicate JSON property in an object we need to edit.
        // A valid layout can still be displayed without a usable concurrency token.
        if (version.HasValue) failure = null;
        return doc;
    }

    bool IndexSpaces()
    {
        if (Value["spaces"] is not JsonArray list) return false;
        foreach (var item in list)
        {
            if (item is not JsonObject space || StringValue(space["id"]) is not { } id ||
                string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl) || StringValue(space["folder"]) is not { } folder ||
                space["terminals"] is not JsonArray addresses || !terminalsBySpace.TryAdd(id, addresses)) return false;
            Projection.AddSpace(id, folder);
            foreach (var node in addresses)
            {
                if (StringValue(node) is not { } address || !LiveTerminal.IsLocal(address)) return false;
                Projection.Place(id, address);
            }
        }
        return true;
    }

    static string? StringValue(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    public bool AppendUnplaced(IEnumerable<LiveTerminal> terminals)
    {
        // Input is already in strip order (snapshot ties by terminal ID, subsequent arrivals last).
        var missing = terminals.Where(t => t.Space.Id != null && Projection.Locate(t).Order == int.MaxValue)
            .GroupBy(t => t.Space.Id!).OrderBy(g => g.Key, StringComparer.Ordinal);
        bool changed = false;
        foreach (var group in missing)
        {
            if (!terminalsBySpace.TryGetValue(group.Key, out var addresses))
            {
                var lead = group.First();
                var folder = MachineDirectory.IsMachineFolder(lead.Folder) ? lead.Folder! :
                    lead.MachineAlias == null ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : "";
                addresses = new JsonArray();
                Value["spaces"]!.AsArray().Add(new JsonObject { ["id"] = group.Key, ["folder"] = folder, ["terminals"] = addresses });
                terminalsBySpace.Add(group.Key, addresses);
                Projection.AddSpace(group.Key, folder);
            }
            foreach (var terminal in group)
            {
                var address = terminal.LocalId;
                addresses.Add(address);
                Projection.Place(group.Key, address);
            }
            changed = true;
        }
        return changed;
    }
}
