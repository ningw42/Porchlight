namespace Porchlight.Multiplexer.HerdrCore;

// Order is local to one machine.
internal sealed class SpaceLayout
{
    // User moves are published as the order of spaces[]; names and IDs do not encode it.
    readonly OrderedDictionary<string, string> folders = new(StringComparer.Ordinal);
    readonly OrderedDictionary<string, string> placements = new(StringComparer.Ordinal);
    public IEnumerable<string> OrderedIds => folders.Keys;
    public IEnumerable<string> LocalIds => placements.Keys;

    public void AddSpace(string spaceId, string folder) => folders.Add(spaceId, folder);
    public void Place(string spaceId, string localId) => placements.TryAdd(localId, spaceId);

    public void RemoveSpace(string spaceId) => folders.Remove(spaceId);
    public void Unplace(string localId) => placements.Remove(localId);

    public TerminalSpace DescribeSpace(string id, string? liveFolder, string home)
    {
        var saved = folders.GetValueOrDefault(id);
        return new(id, FolderName(liveFolder ?? saved ?? "", home)) { Folder = string.IsNullOrEmpty(saved) ? null : saved };
    }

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

    public bool IsPlaced(LiveTerminal terminal) => placements.ContainsKey(terminal.Target.LocalId);

    public (string? SpaceId, int Order) Locate(string localId, string? label)
    {
        int index = placements.IndexOf(localId);
        return index < 0 ? (label, int.MaxValue) : (placements.GetAt(index).Value, index);
    }
}
