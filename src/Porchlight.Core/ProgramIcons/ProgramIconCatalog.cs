using System.Text.Json;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

public enum ProgramIconRole { Terminal, Agent }

public sealed record ProgramIconSpec(string Key, string Glyph, Rgb? DarkTint = null, Rgb? LightTint = null);

public static class ProgramIconCatalog
{
    sealed record Entry(string[]? Aliases, string? DarkTint, string? LightTint);

    static readonly Dictionary<string, ProgramIconSpec> Icons = Load();

    public static ProgramIconSpec Resolve(ProgramIdentity? program, ProgramIconRole role)
    {
        if (program?.Id is { } id && Icons.TryGetValue(id, out var icon)) return icon;
        if (role == ProgramIconRole.Agent) return Icons["agent"];
        return Icons[program is { Id: null } ? "shell" : "program"];
    }

    static Dictionary<string, ProgramIconSpec> Load()
    {
        var catalog = Read<Entry>("catalog");
        var glyphs = Read<string>("Generated.glyphs");
        var icons = new Dictionary<string, ProgramIconSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in catalog)
            icons.Add(key, new(key, glyphs[key], Tint(entry.DarkTint), Tint(entry.LightTint)));

        // Canonical IDs always take precedence over CLI aliases.
        foreach (var (key, entry) in catalog)
            foreach (string alias in entry.Aliases ?? [])
                icons.TryAdd(alias, icons[key]);
        return icons;
    }

    static Rgb? Tint(string? hex)
    {
        if (hex == null) return null;
        var bytes = Convert.FromHexString(hex.AsSpan(1));
        return new Rgb(bytes[0], bytes[1], bytes[2]);
    }

    static Dictionary<string, T> Read<T>(string name)
    {
        using var stream = typeof(ProgramIconCatalog).Assembly.GetManifestResourceStream(
            $"Porchlight.Core.ProgramIcons.{name}.json")
            ?? throw new InvalidOperationException($"Missing program icon resource: {name}.");
        return JsonSerializer.Deserialize<Dictionary<string, T>>(stream, JsonSerializerOptions.Web)!;
    }
}
