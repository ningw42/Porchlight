namespace Porchlight.Core;

// Order is local to one machine.
internal sealed class SpaceLayout
{
    sealed record Definition(string SavedFolder, string? FirstLocalId);
    // User moves are published as the order of spaces[]; names and IDs do not encode it.
    readonly OrderedDictionary<string, Definition> spaces = new(StringComparer.Ordinal);
    readonly OrderedDictionary<string, string> placements = new(StringComparer.Ordinal);
    public IEnumerable<string> OrderedIds => spaces.Keys;

    public void AddSpace(string spaceId, string folder) => spaces.Add(spaceId, new(folder, null));

    public void Place(string spaceId, string localId)
    {
        if (placements.TryAdd(localId, spaceId) && spaces[spaceId].FirstLocalId == null)
            spaces[spaceId] = spaces[spaceId] with { FirstLocalId = localId };
    }

    // Project names when publishing a catalog, not when reading the layout: a terminal's
    // folder can change while the layout document (and the space ID) stays the same.
    public Dictionary<string, TerminalSpace> NameSpaces(Func<string, string?> terminalFolder, string home) =>
        spaces.ToDictionary(kv => kv.Key, kv => {
            var space = kv.Value;
            var name = FolderName(
                (space.FirstLocalId is { } localId ? terminalFolder(localId) : null) ?? space.SavedFolder, home);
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

    public bool IsPlaced(LiveTerminal terminal) => placements.ContainsKey(terminal.LocalId);

    public (string? SpaceId, int Order) Locate(LiveTerminal terminal)
    {
        int index = placements.IndexOf(terminal.LocalId);
        return index < 0 ? (terminal.Space.Id, int.MaxValue) : (placements.GetAt(index).Value, index);
    }
}
