namespace Porchlight.Terminal.Playground;

internal static class ShellCommand
{
    private static string PowerShell => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    internal static string Interactive()
    {
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var pwsh = Path.Combine(folder.Trim('"'), "pwsh.exe");
            if (Path.IsPathFullyQualified(pwsh) && File.Exists(pwsh)) return $"\"{pwsh}\"";
        }
        return File.Exists(PowerShell) ? $"\"{PowerShell}\"" : $"\"{Path.Combine(Environment.SystemDirectory, "cmd.exe")}\"";
    }

    internal static string MouseProbe() => Probe() + " -Mouse";
    internal static string InteractiveMouseProbe() => Probe() + " -InteractiveMouse";
    internal static string Win32MouseProbe() => Probe() + " -Win32Mouse";
    internal static string CompositionProbe() => Probe() + " -Composition";
    internal static string KeyboardProbe() => Probe() + " -Keyboard";
    internal static string Probe() => $"\"{PowerShell}\" -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(AppContext.BaseDirectory, "ConsoleProbe.ps1")}\"";
}
