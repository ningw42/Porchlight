using System.Text;
using System.Text.Json;

namespace Porchlight.Multiplexer.HerdrCore;

// Title filtering uses the original catalog key, including generic categories that aren't program IDs.
internal sealed record ProgramName(string Key, ProgramIdentity Identity);

// Name and alias facts in ProgramNames.json: herdrdev/herdr-app v0.1.18,
// defaults/programs.json (Apache-2.0). No artwork or launch commands are embedded.
// This lookup is independently implemented against that version's src/programs.rs.
internal sealed class ProgramNames
{
    sealed record Entry(string Name, string[]? Match);
    sealed record Table(HashSet<string> Shells, HashSet<string> Interpreters, Dictionary<string, Entry> Programs);

    readonly HashSet<string> shells, interpreters;
    readonly Dictionary<string, ProgramName> keys = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ProgramName> aliases = new(StringComparer.OrdinalIgnoreCase);
    public ProgramName Shell => keys["shell"];

    ProgramNames(Table table)
    {
        shells = table.Shells;
        interpreters = table.Interpreters;
        // herdr-app uses the first matching key in lexical order when names collide.
        foreach (var (key, entry) in table.Programs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var id = key is "agent" or "shell" or "program" ? null : key.ToLowerInvariant();
            var program = new ProgramName(key, new(entry.Name, id));
            keys.TryAdd(key, program);
            foreach (var alias in entry.Match ?? []) aliases.TryAdd(alias, program);
        }
    }

    public static ProgramNames Load()
    {
        using var embedded = typeof(ProgramNames).Assembly.GetManifestResourceStream("Porchlight.Multiplexer.HerdrCore.ProgramNames.json")
            ?? throw new InvalidOperationException("Built-in program names are missing.");
        return new(JsonSerializer.Deserialize<Table>(embedded, JsonSerializerOptions.Web)!);
    }

    ProgramName? Find(string text)
    {
        var key = keys.GetValueOrDefault(text);
        // The generic agent key yields to an alias (notably Cursor's CLI).
        return key == null || key.Key == "agent" ? aliases.GetValueOrDefault(text) ?? key : key;
    }

    ProgramName Identify(string token, string category) => Find(token) ?? new(category, new(token, token.ToLowerInvariant()));

    public ProgramName Agent(string app) => Identify(app, "agent");

    public ProgramName? FromArgv(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty("argv", out var array) ||
            array.ValueKind != JsonValueKind.Array) return null;
        string[] argv;
        try
        {
            argv = array.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray();
        }
        catch (InvalidOperationException) { return null; } // An unpaired surrogate invalidates the whole vector.
        return Resolve(argv);
    }

    static string Basename(string word)
    {
        var name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..].TrimStart('-');
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    static string ScriptName(string word)
    {
        var name = Basename(word);
        int dot = name.LastIndexOf('.');
        return dot >= 0 && name[dot..] is ".js" or ".mjs" or ".cjs" or ".ts" or ".py" or ".rb" ? name[..dot] : name;
    }

    ProgramName? Resolve(ReadOnlySpan<string> argv)
    {
        while (!argv.IsEmpty)
        {
            string first = Basename(argv[0]);
            if (!Wire.ValidText(first)) return null;
            // Shell and interpreter membership, unlike program/alias lookup, is case-sensitive.
            if (shells.Contains(first))
            {
                if (argv.Length > 4 && argv[1].StartsWith('-') && argv[1].EndsWith('c') &&
                    (argv[2].Contains("\"$@\"", StringComparison.Ordinal) ||
                     argv[2] is "command $argv[2..]; exec $argv[1] -i" or "command $argv[2..]; exec $argv[1] -li"))
                {
                    argv = argv[4..];
                    continue;
                }
                if (argv.Length == 4 && argv[1] == "-NoExit" && argv[2] == "-Command" && QuotedWords(argv[3]) is { } words)
                {
                    argv = words;
                    continue;
                }
            }
            if (interpreters.Contains(first))
                foreach (var arg in argv[1..])
                    if (!arg.StartsWith('-') && Find(ScriptName(arg)) is { } match && !interpreters.Contains(match.Key))
                        return match;
            return Identify(first, shells.Contains(first) ? "shell" : "program");
        }
        return null;
    }

    // Decode only the & 'word' 'word' convention used by herdr-app, not PowerShell syntax or expansions.
    static string[]? QuotedWords(string line)
    {
        if (!line.StartsWith("& ", StringComparison.Ordinal)) return null;
        static bool Quote(char ch) => ch is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b';
        List<string> words = [];
        for (int i = 2; i < line.Length;)
        {
            if (line[i] == ' ') { i++; continue; }
            if (!Quote(line[i++])) return null;
            var word = new StringBuilder();
            while (i < line.Length)
            {
                char ch = line[i++];
                if (Quote(ch))
                {
                    if (i == line.Length || !Quote(line[i])) break;
                    ch = line[i++];
                }
                word.Append(ch);
            }
            words.Add(word.ToString());
        }
        return [.. words];
    }
}
