# Inbox Windows PowerShell. Read the console's VT input bytes, not cooked lines or PSReadLine.
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ProbeConsole {
    [DllImport("kernel32")] public static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32")] public static extern bool SetConsoleMode(IntPtr console, uint mode);
}
'@
$vtInput = 0x200
$vtOutput = 1 -bor 2 -bor 4 # processed output, wrap at EOL, virtual terminal processing
if (![ProbeConsole]::SetConsoleMode([ProbeConsole]::GetStdHandle(-10), $vtInput) -or
    ![ProbeConsole]::SetConsoleMode([ProbeConsole]::GetStdHandle(-11), $vtOutput)) { throw 'Raw VT console required.' }
$esc = [char]27
$stdin = [Console]::OpenStandardInput()
function Status([string]$message) { [Console]::Write("$esc[H$esc[2K$message") }
function Expect([string]$sequence) {
    foreach ($byte in [Text.Encoding]::ASCII.GetBytes($sequence)) {
        if ($stdin.ReadByte() -ne $byte) { throw 'Unexpected input' }
    }
}
function Draw([string]$label) {
    $w = [Console]::WindowWidth
    $h = [Console]::WindowHeight
    [Console]::Write("$esc[2J$esc[$h;1H" + ('-' * ($w - 1)))
    Status "$label ${w}x$h"
}
for ($n = 1; $n -le 100; $n++) { [Console]::WriteLine(('{0:D4} history' -f $n)) }
[Console]::Write("$esc[3;1H$esc[2KPRIMARY sentinel")
Status "READY $([Console]::WindowWidth)x$([Console]::WindowHeight)"
while (($key = $stdin.ReadByte()) -ge 0) {
    switch -CaseSensitive ([char]$key) {
        'k' {
            # ConPTY answers CPR itself but forwards the keyboard-flags query to the terminal.
            [Console]::Write("$esc[?u")
            Expect "$esc[?0u"
            Status 'KEY k'
            Expect 'Porchlight'
            [Console]::Write("$esc[?2004h")
            Status 'PASTE plain'
            Expect "$esc[200~Porchlight$esc[201~"
            [Console]::Write("$esc[?2004l")
            Status 'PASTE bracketed'
        }
        'a' { [Console]::Write("$esc[?1049h"); Draw 'ALT' }
        'r' { Draw 'RESIZED' }
        'b' { [Console]::Write("$esc[?1049l") }
        'q' { Status 'DONE'; exit 23 }
        'd' {
            # Not attached to our console: closing ConPTY alone cannot reap this descendant.
            $info = New-Object Diagnostics.ProcessStartInfo "$PSHOME\powershell.exe", '-NoProfile -Command Start-Sleep 120'
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $child = [Diagnostics.Process]::Start($info)
            Status "TREE $PID $($child.Id) END"
            $child.WaitForExit()
        }
    }
}
