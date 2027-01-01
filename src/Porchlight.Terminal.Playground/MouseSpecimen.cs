namespace Porchlight.Terminal.Playground;

internal static class MouseSpecimen
{
    // Keep numbered rows under the pointer for Shift selection and primary history.
    public static byte[] Start(int columns) => [.. Specimen.Selection(columns),
        .. "\x1b[?1002;1006h\x1b[>1s\x1b[H\x1b[2KSGR 1002 + 1006  "u8, .. Specimen.ExampleSite];

    public static ReadOnlySpan<byte> Hover => "\x1b[?1002l\x1b[?1003h\x1b[H\x1b[2KSGR 1003 + 1006"u8;

    private static ReadOnlySpan<byte> Alternate => "\x1b[?1002;1003l\x1b[?1049h\x1b[H\x1b[2K"u8;
    public static readonly byte[] AlternateScroll = [.. Alternate, .. "\x1b[?1007h\x1b[?1l1007 normal"u8];
    public static readonly byte[] ApplicationScroll = [.. Alternate, .. "\x1b[?1007;1h1007 application"u8];
    public static readonly byte[] ScrollOff = [.. Alternate, .. "\x1b[?1007;1l1007 off"u8];
}
