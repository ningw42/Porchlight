using System.Management;

namespace Porchlight.App;

internal static class LocalChassis
{
    internal static Task<ushort[]> ReadAsync() => Task.Run(() =>
    {
        using var searcher = new ManagementObjectSearcher("SELECT ChassisTypes FROM Win32_SystemEnclosure");
        using var enclosures = searcher.Get();
        List<ushort> types = [];
        foreach (ManagementBaseObject enclosure in enclosures)
        {
            using (enclosure)
                if (enclosure["ChassisTypes"] is ushort[] reported) types.AddRange(reported);
        }
        return types.ToArray();
    });
}
