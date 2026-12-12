using System.Text.Json;

namespace Porchlight.Core;

// Project the herdr-app document in saved space, tab and pane order.
internal sealed class SpaceLayout
{
    sealed record Definition(string Name, string SavedFolder, string? FirstTerminal);
    // User moves are published as the order of spaces[]; names and IDs do not encode it.
    readonly OrderedDictionary<string, Definition> spaces = new(StringComparer.Ordinal);
    sealed record Tab(string SpaceId, string? Name);
    readonly OrderedDictionary<string, Tab> panes = new(StringComparer.Ordinal);
    public IEnumerable<string> OrderedIds => spaces.Keys;

    public static SpaceLayout Read(JsonElement value)
    {
        var layout = new SpaceLayout();
        foreach (var entry in Items(value, "spaces"))
        {
            if (Text(entry, "id") is not { } id || layout.spaces.ContainsKey(id)) continue;
            string? first = null;
            foreach (var tab in Items(entry, "tabs"))
            {
                var lead = layout.ReadTab(id, tab);
                first ??= lead;
            }
            layout.spaces.Add(id, new(StringValue(entry, "name") ?? "", StringValue(entry, "folder") ?? "", first));
        }
        return layout;
    }

    string? ReadTab(string spaceId, JsonElement tab)
    {
        var placement = new Tab(spaceId, Text(tab, "name"));
        string? first = null;
        List<string> floats = [];
        Visit(Property(tab, "root"));
        foreach (var address in floats) panes.TryAdd(address, placement);
        return first;

        void Visit(JsonElement node)
        {
            switch (Text(node, "type"))
            {
                case "block":
                    var terminal = StringValue(Property(node, "content"), "terminal");
                    first ??= terminal;
                    if (LiveTerminal.IsAddress(terminal)) panes.TryAdd(terminal!, placement);
                    break;
                case "row": case "column": case "stack":
                    foreach (var child in Items(node, "children")) Visit(child);
                    break;
            }
            // Floats belong to the tab, but aren't ordinary blocks in Node::terminals().
            foreach (var floating in Items(node, "floating"))
                if (StringValue(Property(floating, "content"), "terminal") is { } address && LiveTerminal.IsAddress(address))
                    floats.Add(address);
        }
    }

    // Project names when publishing a catalog, not when reading the layout: a pane's
    // folder can change while the layout document (and the space ID) stays the same.
    public Dictionary<string, TerminalSpace> NameSpaces(Func<string, string?> terminalFolder, string home) =>
        spaces.ToDictionary(kv => kv.Key, kv => {
            var space = kv.Value;
            var name = space.Name.Length != 0 ? space.Name : FolderName(
                (space.FirstTerminal is { } address ? terminalFolder(address) : null) ?? space.SavedFolder, home);
            return new TerminalSpace(kv.Key, name) { Folder = space.SavedFolder.Length == 0 ? null : space.SavedFolder };
        }, StringComparer.Ordinal);

    internal static string FolderName(string path, string home)
    {
        if (path.Length == 0) return "~";
        var trimmed = path.TrimEnd('/', '\\');
        home = home.TrimEnd('/', '\\');
        if (SamePath(trimmed, home)) return "~";
        if (trimmed.Length == 0) return path[..1];
        return trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
    }

    static bool SamePath(string left, string right)
    {
        if (left == right) return true;
        if (!OperatingSystem.IsWindows() || left.Length != right.Length) return false;
        // Rust's eq_ignore_ascii_case folds only A-Z, even within a Unicode path.
        static char Fold(char c) => char.IsAsciiLetterUpper(c) ? (char)(c + 32) : c;
        for (int i = 0; i < left.Length; i++) if (Fold(left[i]) != Fold(right[i])) return false;
        return true;
    }

    public (string? SpaceId, string? StoredName, int Order) Locate(LiveTerminal terminal)
    {
        var address = terminal.Address;
        int slash = address.IndexOf('/');
        // A remote document's machine-local key takes priority over a qualified key.
        int index = slash < 0 ? -1 : panes.IndexOf(address[(slash + 1)..]);
        if (index < 0) index = panes.IndexOf(address);
        if (index < 0) return (terminal.Space.Id, terminal.Name, int.MaxValue);
        var tab = panes.GetAt(index).Value;
        // A placed but unnamed tab follows its program, even if hc run supplied a launch name.
        return (tab.SpaceId, tab.Name, index);
    }

    static JsonElement Property(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var field) ? field : default;
    static IEnumerable<JsonElement> Items(JsonElement obj, string key) =>
        Property(obj, key) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : [];
    static string? StringValue(JsonElement obj, string key) =>
        Property(obj, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    internal static ulong? Number(JsonElement obj, string key) =>
        Property(obj, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetUInt64(out var n) ? n : null;
    internal static string? Text(JsonElement obj, string key) => StringValue(obj, key) is { } s &&
        !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl) ? s : null;
}
