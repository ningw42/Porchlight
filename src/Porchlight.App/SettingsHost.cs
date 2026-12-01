using System.Runtime.InteropServices;
using Microsoft.Windows.Storage;
using Porchlight.Core.Configuration;

namespace Porchlight.App;

internal static class SettingsHost
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);

    internal static StorageRoot? Resolve(LaunchOptions options) =>
        options.Storage.Resolve(
            options.LaunchDirectory,
            ProbePackageIdentity,
            () => ApplicationData.GetDefault().LocalPath,
            () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    static int ProbePackageIdentity()
    {
        uint length = 0;
        return GetCurrentPackageFullName(ref length, nint.Zero);
    }
}
