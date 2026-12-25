namespace Porchlight.Core;

public static class LocalMachineGlyph
{
    public const string Desktop = "\uE977";
    const string Laptop = "\uE7F8", Tablet = "\uE70A";

    public static async Task<string> DetectAsync(Task<ushort[]> chassisTypes)
    {
        ushort[] types;
        try { types = await chassisTypes.ConfigureAwait(false); }
        catch (Exception) { return Desktop; } // Chassis information is only a hint.

        foreach (var type in types)
        {
            // SMBIOS enclosure types, in the order reported by Windows.
            if (type is 8 or 9 or 10 or 14 or 31) return Laptop; // Portable, laptop, notebook, subnotebook, convertible
            if (type is 30 or 32) return Tablet; // Tablet, detachable
        }
        return Desktop;
    }
}
