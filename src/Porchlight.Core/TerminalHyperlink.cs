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
            for (int i = 1; i < parts.Length; ++i)
            {
                var segment = DecodeSegment(parts[i]);
                if (segment == null) return null;
                if (drive && i == 1)
                {
                    if (parts.Length < 3 || segment.Length != 2 || !char.IsAsciiLetter(segment[0]) || segment[1] != ':') return null;
                }
                else if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.Any(char.IsControl)) return null;
                parts[i] = segment;
            }
            if (!drive && parts[1].TrimEnd(' ', '.').Length == 0) return null; // Require an actual WSL share name.
            string path = string.Join('\\', parts, 1, parts.Length - 1);
            return new(Path.GetFullPath(drive ? path : $@"\\{host}\{path}"), true);
        }
        catch (ArgumentException) { return null; } // Includes invalid UTF-8/UTF-16.
        catch (PathTooLongException) { return null; }
    }

    static readonly UTF8Encoding Utf8 = new(false, true);

    static string? DecodeSegment(string segment)
    {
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
