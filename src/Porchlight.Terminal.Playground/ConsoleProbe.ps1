# Inbox Windows PowerShell. Read console records or raw VT, not cooked lines or PSReadLine.
param([switch]$Keyboard)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ProbeConsole {
    [DllImport("kernel32")] public static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32")] public static extern bool SetConsoleMode(IntPtr console, uint mode);
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    struct InputRecord {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(4)] public int Down;
        [FieldOffset(8)] public ushort Count;
        [FieldOffset(10)] public ushort Key;
        [FieldOffset(12)] public ushort Scan;
        [FieldOffset(14)] public ushort Character;
        [FieldOffset(16)] public uint State;
    }
    [DllImport("kernel32")] static extern bool ReadConsoleInputW(IntPtr input, out InputRecord record, uint length, out uint read);
    public static bool ExpectPlainK(bool down) {
        InputRecord record;
        uint read;
        do {
            if (!ReadConsoleInputW(GetStdHandle(-10), out record, 1, out read) || read != 1)
                throw new Exception("Console input failed");
        } while (record.Type != 1);
        const uint numLockOn = 0x20;
        if ((record.Down != 0) != down || record.Count != 1 || record.Key != 'K' || record.Scan != 0x25 ||
            record.Character != 'k' || (record.State & ~numLockOn) != 0)
            throw new Exception("Unexpected Win32 key record");
        return (record.State & numLockOn) != 0;
    }
}
'@
$inputHandle = [ProbeConsole]::GetStdHandle(-10)
$vtInput = 0x200
$inputMode = if ($Keyboard) { 0 } else { $vtInput }
$vtOutput = 1 -bor 2 -bor 4 # processed output, wrap at EOL, virtual terminal processing
if (![ProbeConsole]::SetConsoleMode($inputHandle, $inputMode) -or
    ![ProbeConsole]::SetConsoleMode([ProbeConsole]::GetStdHandle(-11), $vtOutput)) { throw 'Raw VT console required.' }
$esc = [char]27
$stdin = [Console]::OpenStandardInput()
function Status([string]$message) { [Console]::Write("$esc[H$esc[2K$message") }
function Expect([string]$sequence) {
    foreach ($byte in [Text.Encoding]::ASCII.GetBytes($sequence)) {
        if ($stdin.ReadByte() -ne $byte) { throw 'Unexpected input' }
    }
}
if ($Keyboard) {
    # Read KEY_EVENT_RECORDs before enabling VT input so a plain character
    # cannot stand in for a physical press, repeat or release.
    Status 'WIN32 READY'
    $numLock = [ProbeConsole]::ExpectPlainK($true)
    Status 'WIN32 PRESS'
    if ($numLock -ne [ProbeConsole]::ExpectPlainK($true)) { throw 'Lock state changed.' }
    Status 'WIN32 REPEAT'
    if ($numLock -ne [ProbeConsole]::ExpectPlainK($false)) { throw 'Lock state changed.' }
    if (![ProbeConsole]::SetConsoleMode($inputHandle, $vtInput)) { throw 'VT input required.' }
    [Console]::Write("$esc[>10u") # REPORT_EVENTS | REPORT_ALL
    Status 'KITTY READY'
    # Kitty adds 128 for Num Lock and omits the default modifier on press.
    $modifier = if ($numLock) { 129 } else { 1 }
    if ($numLock) { Expect "$esc[107;129u" } else { Expect "$esc[107u" }
    Status 'KITTY PRESS'
    Expect "$esc[107;${modifier}:2u"
    Status 'KITTY REPEAT'
    Expect "$esc[107;${modifier}:3u"
    [Console]::Write("$esc[<u$esc[?1004h")
    Status 'FOCUS READY'
    Expect "$esc[O"
    Status 'HIDDEN'
    Expect "$esc[I"
    Status 'VISIBLE'
    Expect "$esc[O"
    Status 'COVERED'
    Expect "$esc[I"
    Status 'FOCUS DONE'
    exit 0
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
            # Check the keyboard-flags reply at the child, not just on the host.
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
        'i' {
            if ($env:TERM_PROGRAM -cne 'ghostty' -or $env:TERM -cne 'xterm-256color') { throw 'Wrong terminal identity' }
            # Read the cell first, then check text pixels and characters against the live console grid.
            [Console]::Write("$esc[16t$esc[14t$esc[18t${esc}_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA$esc\")
            Expect "$esc[6;"
            $cell = ''
            while (($byte = $stdin.ReadByte()) -ne [int][char]'t') {
                if ($byte -lt 0 -or $cell.Length -ge 20) { throw 'Missing cell size' }
                $cell += [char]$byte
            }
            if ($cell -notmatch '^([1-9]\d*);([1-9]\d*)$') { throw 'Invalid cell size' }
            $ch, $cw = [int]$Matches[1], [int]$Matches[2]
            $h, $w = [Console]::WindowHeight, [Console]::WindowWidth
            Expect "$esc[4;$($h * $ch);$($w * $cw)t$esc[8;${h};${w}t"
            Expect "${esc}_Gi=31;OK$esc\"
            $red = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP4z8DwHwAFAAH/VscvDQAAAABJRU5ErkJggg=='
            [Console]::Write("$esc[?25l$esc[2J$esc[2;1H${esc}_Ga=T,f=100,i=1,c=8,r=3,C=1;$red$esc\")
            Expect "${esc}_Gi=1;OK$esc\"
            [Console]::Write("$esc[HBEFORE$esc[5;1HAFTER$esc[6;1HSIZE ${w}x$h ${cw}x$ch$esc[2;1H")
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
