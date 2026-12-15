using System.Text.Json;
using System.Text.Json.Nodes;

namespace Porchlight.Core;

internal enum LayoutFailure { CannotSave, UnsupportedSchema }

internal sealed class LayoutDocument
{
    public const string Name = "porchlight";
    static readonly JsonSerializerOptions Strict = new() { AllowDuplicateProperties = false };
    public ulong Version { get; private set; }
    public JsonObject Value { get; }
    public SpaceLayout Projection { get; } = new();
    // Keep the actual arrays so edits leave every other property on the original objects intact.
    readonly Dictionary<string, JsonArray> terminalsBySpace = new(StringComparer.Ordinal);

    LayoutDocument(JsonObject value, ulong version) => (Value, Version) = (value, version);

    public static LayoutDocument? Open(JsonElement read, out LayoutFailure? failure)
    {
        failure = LayoutFailure.CannotSave;
        if (read.ValueKind != JsonValueKind.Object) return null;
        JsonObject result;
        try { result = read.Deserialize<JsonObject>(Strict)!; }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return null; } // Duplicate properties, including in unknown fields.

        if (!result.TryGetPropertyValue("value", out var node)) return null;
        var version = Wire.Number(read, "version");
        if (version == 0 && node == null)
        {
            failure = null;
            return new(new JsonObject { ["schema"] = 1, ["spaces"] = new JsonArray() }, 0);
        }
        if (node is not JsonObject value || value["schema"] is not JsonValue schema ||
            schema.GetValueKind() != JsonValueKind.Number) return null;
        var token = schema.GetValue<JsonElement>().GetRawText();
        if (token != "1")
        {
            // Only a well-formed envelope with an integer schema warrants an upgrade warning.
            if (version.HasValue && !token.AsSpan().ContainsAny('.', 'e', 'E')) failure = LayoutFailure.UnsupportedSchema;
            return null;
        }
        var doc = new LayoutDocument(value, version.GetValueOrDefault());
        if (!doc.IndexSpaces()) return null;
        // A valid layout can still be displayed without a usable concurrency token.
        if (version.HasValue) failure = null;
        return doc;
    }

    public bool Acknowledge(JsonElement reply)
    {
        if (Version == ulong.MaxValue || Wire.Number(reply, "version") != Version + 1) return false;
        Version++;
        return true;
    }

    bool IndexSpaces()
    {
        if (Value["spaces"] is not JsonArray list) return false;
        foreach (var item in list)
        {
            if (item is not JsonObject space || StringValue(space["id"]) is not { } id ||
                !Wire.ValidText(id) || StringValue(space["folder"]) is not { } folder ||
                space["terminals"] is not JsonArray localIds || !terminalsBySpace.TryAdd(id, localIds)) return false;
            Projection.AddSpace(id, folder);
            foreach (var node in localIds)
            {
                if (StringValue(node) is not { } localId || !LiveTerminal.IsLocal(localId)) return false;
                Projection.Place(id, localId);
            }
        }
        return true;
    }

    static string? StringValue(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    // Unlike the first-placement projection, a saved ID can keep several spaces from being pruned.
    public IEnumerable<string> SavedTabs(string spaceId) => terminalsBySpace[spaceId].Select(id => id!.GetValue<string>());

    // Run after appends so a newly adopted tab keeps its space (and any unknown fields) intact.
    public bool Prune(IReadOnlySet<string> ended)
    {
        bool changed = false;
        var spaces = Value["spaces"]!.AsArray();
        for (int i = spaces.Count - 1; i >= 0; i--)
        {
            var spaceId = spaces[i]!["id"]!.GetValue<string>();
            var terminals = terminalsBySpace[spaceId];
            if (ended.Count != 0)
            {
                for (int j = terminals.Count - 1; j >= 0; j--)
                {
                    var id = terminals[j]!.GetValue<string>();
                    if (!ended.Contains(id)) continue;
                    terminals.RemoveAt(j);
                    Projection.Unplace(id);
                    changed = true;
                }
            }
            if (terminals.Count != 0) continue;
            spaces.RemoveAt(i);
            terminalsBySpace.Remove(spaceId);
            Projection.RemoveSpace(spaceId);
            changed = true;
        }
        return changed;
    }

    public bool AppendUnplaced(IEnumerable<LiveTerminal> terminals)
    {
        // Input is already in strip order (snapshot ties by terminal ID, subsequent arrivals last).
        var missing = terminals.Where(t => !t.IsEphemeral && !Projection.IsPlaced(t))
            .GroupBy(t => t.Space.Id).OrderBy(g => g.Key, StringComparer.Ordinal);
        bool changed = false;
        foreach (var group in missing)
        {
            if (!terminalsBySpace.TryGetValue(group.Key, out var localIds))
            {
                var lead = group.First();
                var folder = MachineDirectory.IsMachineFolder(lead.Folder) ? lead.Folder! :
                    lead.MachineAlias == null ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : "";
                localIds = new JsonArray();
                Value["spaces"]!.AsArray().Add(new JsonObject { ["id"] = group.Key, ["folder"] = folder, ["terminals"] = localIds });
                terminalsBySpace.Add(group.Key, localIds);
                Projection.AddSpace(group.Key, folder);
            }
            foreach (var terminal in group)
            {
                var localId = terminal.LocalId;
                localIds.Add(localId);
                Projection.Place(group.Key, localId);
            }
            changed = true;
        }
        return changed;
    }
}
