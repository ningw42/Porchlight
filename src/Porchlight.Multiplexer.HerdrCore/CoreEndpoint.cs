using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;

namespace Porchlight.Multiplexer.HerdrCore;

internal sealed record CoreEndpoint
{
    public const string Prefix = @"\\.\pipe\";
    internal const string InvalidPipeMessage = @"Select a local Windows core pipe, for example \\.\pipe\herdr-core-user-default.sock.";
    internal const string InvalidSessionMessage = "Invalid HC_SESSION. Correct it or select the exact core pipe.";
    internal const string UnreadableConfigMessage = "Cannot read herdr-core config.toml. Check permissions or select the exact core pipe.";
    internal const string InvalidConfigMessage = "Invalid herdr-core config.toml. Correct it or select the exact core pipe.";
    internal const string InvalidConfigSocketTypeMessage = "herdr-core config.socket must be a pipe path string.";
    internal const string UnreadableEnvironmentMessage = "Cannot read herdr-core configuration. Check your environment and config.toml, or select the exact core pipe.";

    public string Path { get; }
    public bool IsExplicit { get; }
    internal string PipeName => Path[Prefix.Length..];

    private CoreEndpoint(string path, bool isExplicit)
    {
        if (!path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || path.Length > 256)
            throw new CoreException(InvalidPipeMessage);
        string pipeName = path[Prefix.Length..];
        if (pipeName is "" or "." or ".." ||
            pipeName.Equals("anonymous", StringComparison.OrdinalIgnoreCase) ||
            pipeName.Any(c => char.IsControl(c) || "/\\:".Contains(c)))
            throw new CoreException(InvalidPipeMessage);
        Path = path;
        IsExplicit = isExplicit;
    }

    public static CoreEndpoint Select(string path)
    {
        if (path is null) throw new CoreException(InvalidPipeMessage);
        return new(path, isExplicit: true);
    }

    internal static CoreEndpoint Discover(Func<string, string?> env, Func<string, string?> readConfig)
    {
        string? ReadEnv(string name)
        {
            try { return env(name); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or NotSupportedException)
            { throw new CoreException(UnreadableEnvironmentMessage); }
        }

        // Match upstream herdr-core Paths::from_env: validate HC_SESSION on every discovered endpoint,
        // even when HC_SOCKET or config.toml socket overrides the pipe path.
        string session = ReadEnv("HC_SESSION")?.Trim() is { Length: > 0 } s ? s : "default";
        if (session is "." or ".." || session.IndexOfAny("/\\:*?\"<>|".ToCharArray()) >= 0 || session.Any(char.IsControl))
            throw new CoreException(InvalidSessionMessage);

        if (ReadEnv("HC_SOCKET") is { Length: > 0 } socket)
            return new(socket, isExplicit: false);

        // Match upstream herdr-core platform/windows.rs config_dir precedence:
        // XDG_CONFIG_HOME (non-empty) -> APPDATA -> (USERPROFILE ?? C:\)\AppData\Roaming.
        string home = ReadEnv("XDG_CONFIG_HOME") is { Length: > 0 } xdg
            ? xdg
            : ReadEnv("APPDATA") ?? System.IO.Path.Combine(ReadEnv("USERPROFILE") ?? @"C:\", "AppData", "Roaming");

        string? text = null;
        try
        {
            var config = System.IO.Path.Combine(home, "herdr-core", "config.toml");
            text = readConfig(config);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException)
        {
            throw new CoreException(UnreadableConfigMessage);
        }

        if (text != null)
        {
            try
            {
                SyntaxParser.ParseStrict(text); // Deserializing a TomlTable alone accepts duplicate keys.
                if (TomlSerializer.Deserialize<TomlTable>(text)!.TryGetValue("socket", out var value))
                    return new(value as string ?? throw new CoreException(InvalidConfigSocketTypeMessage), isExplicit: false);
            }
            catch (TomlException) { throw new CoreException(InvalidConfigMessage); }
        }

        string user = new((ReadEnv("USERNAME") ?? "").Where(char.IsAsciiLetterOrDigit).ToArray());
        return new($"{Prefix}herdr-core-{user}-{session}.sock", isExplicit: false);
    }
}
