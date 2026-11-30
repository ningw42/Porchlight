using System.Text.Json;
using System.Text.Json.Nodes;

namespace Porchlight.Core;

// Edit only spaces[] and tabs[]. Existing tab contents belong to their author.
internal sealed class LayoutDocument
{
    public JsonObject Value { get; }
    readonly Dictionary<string, JsonObject> spaces = new(StringComparer.Ordinal);
    readonly HashSet<string> tabIds = new(StringComparer.Ordinal);

    LayoutDocument(JsonObject value) => Value = value;

    public static LayoutDocument? Open(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return new(new()); // Explicitly empty, not a missing reply.
        if (value.ValueKind != JsonValueKind.Object) return null;
        var doc = new LayoutDocument(JsonObject.Create(value)!);
        try { return doc.IndexTabs() ? doc : null; }
        catch (ArgumentException) { return null; } // Duplicate JSON property in an object we need to edit.
    }

    bool IndexTabs()
    {
        if (!Value.ContainsKey("spaces")) return true;
        if (Value["spaces"] is not JsonArray list) return false;
        foreach (var item in list)
        {
            if (item is not JsonObject space || Id(space) is not { } id || !spaces.TryAdd(id, space)) return false;
            if (!space.ContainsKey("tabs")) continue;
            if (space["tabs"] is not JsonArray tabs) return false;
            foreach (var entry in tabs)
            {
                if (entry is not JsonObject tab) return false;
                if (Id(tab) is { } tabId) tabIds.Add(tabId);
            }
        }
        return true;
    }

    static string? Id(JsonObject obj) => obj["id"] is JsonValue v && v.TryGetValue<string>(out var id) && id.Length != 0 ? id : null;

    public SpaceLayout Project() => SpaceLayout.Read(JsonSerializer.SerializeToElement(Value));

    public bool AppendUnplaced(IEnumerable<LiveTerminal> terminals, SpaceLayout layout)
    {
        // Input is already in strip order (snapshot ties by terminal ID, subsequent arrivals last).
        var missing = terminals.Where(t => t.Space.Id != null && layout.Locate(t).Order == int.MaxValue)
            .GroupBy(t => t.Space.Id!).OrderBy(g => g.Key, StringComparer.Ordinal);
        bool changed = false;
        foreach (var group in missing)
        {
            if (!spaces.TryGetValue(group.Key, out var space))
            {
                var lead = group.First();
                var folder = MachineDirectory.IsMachineFolder(lead.Folder) ? lead.Folder :
                    lead.MachineAlias == null ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : "";
                space = new JsonObject { ["id"] = group.Key, ["name"] = "", ["folder"] = folder };
                (Value["spaces"] ??= new JsonArray()).AsArray().Add(space);
                spaces.Add(group.Key, space);
            }
            var tabs = (space["tabs"] ??= new JsonArray()).AsArray();
            foreach (var terminal in group)
            {
                var tab = terminal.TabId is { } label && !tabIds.Contains(label) ? label : $"tb{Guid.NewGuid():N}";
                tabIds.Add(tab);
                var address = terminal.Address[(terminal.Address.IndexOf('/') + 1)..];
                var pane = new JsonObject { ["id"] = $"p{Guid.NewGuid():N}", ["type"] = "block", ["content"] = new JsonObject { ["terminal"] = address } };
                tabs.Add(new JsonObject { ["id"] = tab, ["name"] = "", ["root"] = new JsonObject {
                    ["id"] = tab, ["type"] = "row", ["children"] = new JsonArray(pane) } });
            }
            changed = true;
        }
        return changed;
    }
}
