using System.Text;

namespace Porchlight.Core;

public sealed class TerminalHyperlink
{
    public string Destination { get; }
    public bool IsFile { get; }

    private TerminalHyperlink(string destination, bool isFile) => (Destination, IsFile) = (destination, isFile);

    public void Open(Action<string> shellOpen)
    {
        try
        {
            if (!IsFile || Path.Exists(Destination)) shellOpen(Destination);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException) { } // No handler, or gone since the probe.
    }

    public static TerminalHyperlink? Resolve(string? raw, bool isLocal)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl)) return null;
        if ((raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(raw, UriKind.Absolute, out var web) && web.Host.Length != 0 && web.IsWellFormedOriginalString())
            return new(web.AbsoluteUri, false);
        if (!isLocal || !raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;

        // Uri maps localhost to UNC and rejects wsl$. Split the explicit authority before decoding anything.
        int suffix = raw.IndexOfAny(['?', '#'], 7);
        var parts = raw[7..(suffix < 0 ? raw.Length : suffix)].Split('/');
        if (parts.Length < 2) return null;
        string host = parts[0].ToLowerInvariant();
        bool drive = host is "" or "localhost";
        if (!drive && host is not ("wsl.localhost" or "wsl$")) return null;
        try
        {
            var volume = DecodeSegment(parts[1]);
            if (volume == null) return null;
            if (drive)
            {
                if (parts.Length < 3 || volume.Length != 2 || !char.IsAsciiLetter(volume[0]) || volume[1] != ':') return null;
            }
            else if (!ValidName(volume) || volume.TrimEnd('.', ' ').Length == 0) return null;

            // Normalize lexically: GetFullPath can probe the filesystem to expand short names.
            // Dot segments can remove a name, but never the drive or distro that owns the path.
            List<string> names = [];
            foreach (var encoded in parts.AsSpan(2))
            {
                var name = DecodeSegment(encoded);
                if (name is "" or ".") continue;
                if (name == "..") { if (names.Count > 0) names.RemoveAt(names.Count - 1); continue; }
                if (name == null || !ValidName(name) || drive && IsDosDevice(name)) return null;
                names.Add(name);
            }
            string root = drive ? volume : $@"\\{host}\{volume}";
            if (parts.Length == 2) return new(root, true); // Bare WSL share.
            if (names.Count > 0 && parts[^1].Length == 0) names.Add("");
            return new(root + '\\' + string.Join('\\', names), true);
        }
        catch (ArgumentException) { return null; } // Strict UTF-8/UTF-16 decoding failed.
    }

    static bool ValidName(string name) => name.Length != 0 &&
        name.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*']) < 0 && !name.Any(char.IsControl);

    // Win32 resolves these drive names as devices even with an extension; they aren't files or folders.
    static bool IsDosDevice(string name)
    {
        string stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]);
    }

    static readonly UTF8Encoding Utf8 = new(false, true);

    static string? DecodeSegment(string segment)
    {
        // RFC 3986 pchar (also accept literal Unicode IRI characters). Escaped bytes are checked after decoding.
        if (segment.Any(c => char.IsAscii(c) && !char.IsAsciiLetterOrDigit(c) && !"-._~!$&'()*+,;=:@%".Contains(c))) return null;
        var bytes = Utf8.GetBytes(segment);
        int written = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != '%') { bytes[written++] = bytes[i]; continue; }
            if (i + 2 >= bytes.Length || !Uri.IsHexDigit((char)bytes[i + 1]) || !Uri.IsHexDigit((char)bytes[i + 2])) return null;
            bytes[written++] = (byte)((Uri.FromHex((char)bytes[i + 1]) << 4) | Uri.FromHex((char)bytes[i + 2]));
            i += 2;
        }
        return Utf8.GetString(bytes, 0, written);
    }
}
