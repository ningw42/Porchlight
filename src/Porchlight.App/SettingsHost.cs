using Microsoft.Windows.Storage;
using Porchlight.Core.Configuration;
using Windows.Win32;

namespace Porchlight.App;

internal static class SettingsHost
{
    internal static StorageRoot? Resolve(LaunchOptions options) =>
        options.Storage.Resolve(
            options.LaunchDirectory,
            ProbePackageIdentity,
            () => ApplicationData.GetDefault().LocalPath,
            () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    static int ProbePackageIdentity()
    {
        uint length = 0;
        return (int)PInvoke.GetCurrentPackageFullName(ref length, default);
    }
}
