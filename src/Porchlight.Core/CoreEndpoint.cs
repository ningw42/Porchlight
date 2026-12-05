using Tomlyn;

namespace Porchlight.Core;

internal sealed record CoreEndpoint
{
    public const string Prefix = @"\\.\pipe\";
    public string Path { get; }
    public bool IsExplicit { get; }
    internal string PipeName => Path[Prefix.Length..];

    private CoreEndpoint(string path, bool isExplicit)
    {
        if (!path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || path.Length > 256 ||
            path[Prefix.Length..] is "" or "." or ".." || path[Prefix.Length..].Any(c => char.IsControl(c) || "/\\:".Contains(c)))
            throw new ArgumentException(@"Select a local Windows core pipe, for example \\.\pipe\herdr-core-user-default.sock.");
        Path = path;
        IsExplicit = isExplicit;
    }

    public static CoreEndpoint Select(string path) => new(path, isExplicit: true);
    public static CoreEndpoint Discover() => Discover(Environment.GetEnvironmentVariable, File.ReadAllText);

    internal static CoreEndpoint Discover(Func<string, string?> env, Func<string, string?> readConfig)
    {
        if (env("HC_SOCKET") is { Length: > 0 } socket) return new(socket, isExplicit: false);
        var home = env("XDG_CONFIG_HOME") is { Length: > 0 } xdg
            ? xdg
            : env("APPDATA") is { Length: > 0 } appData
                ? appData
                : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string? text = null;
        if (!string.IsNullOrEmpty(home))
        {
            var config = System.IO.Path.Combine(home, "herdr-core", "config.toml");
            try { text = readConfig(config); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            { throw new IOException("Cannot read HerdR config.toml. Check permissions or select the exact core pipe."); }
        }
        if (text != null)
        {
            var parsed = Toml.Parse(text);
            if (parsed.HasErrors) throw new FormatException("Invalid HerdR config.toml. Correct it or select the exact core pipe.");
            if (parsed.ToModel().TryGetValue("socket", out var value))
                return new(value as string ?? throw new FormatException("HerdR config.socket must be a pipe path string."), isExplicit: false);
        }
        string session = env("HC_SESSION")?.Trim() is { Length: > 0 } s ? s : "default";
        if (session is "." or ".." || session.IndexOfAny("/\\:*?\"<>|".ToCharArray()) >= 0 || session.Any(char.IsControl))
            throw new ArgumentException("Invalid HC_SESSION. Correct it or select the exact core pipe.");
        string user = new((env("USERNAME") ?? "").Where(char.IsAsciiLetterOrDigit).ToArray());
        return new($"{Prefix}herdr-core-{user}-{session}.sock", isExplicit: false);
    }
}
