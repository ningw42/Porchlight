# Read only the unpackaged Windows App SDK registration for this executable. Include key write
# times: even Register() rewriting an identical LocalServer32 command must not go unnoticed.
Add-Type @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

public static class FixtureNotificationRegistration {
    [DllImport("advapi32.dll", ExactSpelling=true)]
    static extern int RegQueryInfoKeyW(SafeRegistryHandle key, IntPtr cls, IntPtr clsLen, IntPtr reserved,
        IntPtr subKeys, IntPtr maxKey, IntPtr maxClass, IntPtr values, IntPtr maxName, IntPtr maxData, IntPtr security, out long written);

    public static string Snapshot(string exe) {
        var keys = new SortedDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Record(RegistryKey key) {
            var z = IntPtr.Zero;
            int error = RegQueryInfoKeyW(key.Handle, z,z,z,z,z,z,z,z,z,z, out long written);
            if (error != 0) throw new Win32Exception(error);
            keys[key.Name] = written;
        }
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var classes = user.OpenSubKey(@"Software\Classes\CLSID");
        var activators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in classes?.GetSubKeyNames() ?? Array.Empty<string>()) {
            using var clsid = classes.OpenSubKey(id);
            using var server = clsid?.OpenSubKey("LocalServer32");
            if (server?.GetValue(null) is string command && command.Contains(exe, StringComparison.OrdinalIgnoreCase)) {
                Record(clsid); Record(server); activators.Add(id);
            }
        }
        using var apps = user.OpenSubKey(@"Software\Classes\AppUserModelId");
        string pathId = exe.Replace('\\', '.');
        using var mapping = apps?.OpenSubKey(pathId);
        string appId = mapping?.GetValue("NotificationGUID") as string;
        foreach (var id in apps?.GetSubKeyNames() ?? Array.Empty<string>()) {
            using var app = apps.OpenSubKey(id);
            if (app != null && (id.Equals(pathId, StringComparison.OrdinalIgnoreCase) || id.Equals(appId, StringComparison.OrdinalIgnoreCase) ||
                activators.Contains(app.GetValue("CustomActivator") as string) ||
                (app.GetValue("IconUri") as string)?.Contains(exe, StringComparison.OrdinalIgnoreCase) == true)) Record(app);
        }
        return string.Join("\n", keys);
    }
}
'@

function Assert-NotificationRegistrationUnchanged($executable, [scriptblock]$run) {
    $before = [FixtureNotificationRegistration]::Snapshot($executable)
    $passed = $false
    try {
        & $run
        $passed = $true
    } finally {
        try {
            if ([FixtureNotificationRegistration]::Snapshot($executable) -cne $before) {
                throw "The fixture changed notification registration in HKCU: $executable"
            }
        } catch {
            if ($passed) { throw }
            Write-Warning $_ # Preserve the original suite failure as well.
        }
    }
}
