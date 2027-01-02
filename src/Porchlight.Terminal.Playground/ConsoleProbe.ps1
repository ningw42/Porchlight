# Inbox Windows PowerShell. Read console records or raw VT, not cooked lines or PSReadLine.
param([switch]$Composition, [switch]$Keyboard, [switch]$Mouse, [switch]$Win32Mouse, [switch]$InteractiveMouse)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ProbeConsole {
    [DllImport("kernel32")] public static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32")] public static extern bool SetConsoleMode(IntPtr console, uint mode);
    [DllImport("kernel32")] public static extern bool SetConsoleCP(uint codePage);
    [DllImport("kernel32")] public static extern uint GetConsoleCP();
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    struct InputRecord {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(4)] public int Down;
        [FieldOffset(8)] public ushort Count;
        [FieldOffset(10)] public ushort Key;
        [FieldOffset(12)] public ushort Scan;
        [FieldOffset(14)] public ushort Character;
        [FieldOffset(16)] public uint State;
        [FieldOffset(4)] public short MouseX;
        [FieldOffset(6)] public short MouseY;
        [FieldOffset(8)] public uint Buttons;
        [FieldOffset(16)] public uint MouseFlags;
    }
    [DllImport("kernel32")] static extern bool ReadConsoleInputW(IntPtr input, out InputRecord record, uint length, out uint read);
    static InputRecord ReadRecord() {
        InputRecord record;
        uint read;
        if (!ReadConsoleInputW(GetStdHandle(-10), out record, 1, out read) || read != 1)
            throw new Exception("Console input failed");
        return record;
    }
    public static void ExpectMouse(uint buttons) {
        InputRecord record;
        do { record = ReadRecord(); } while (record.Type == 4 || record.Type == 16); // resize or focus
        if (record.Type != 2 || record.MouseX != 3 || record.MouseY != 1 ||
            record.Buttons != buttons || record.MouseFlags != 0)
            throw new Exception("Unexpected Win32 mouse record");
    }
    public static bool ExpectPlainK(bool down) {
        InputRecord record;
        do { record = ReadRecord(); } while (record.Type != 1);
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
# ENABLE_EXTENDED_FLAGS | ENABLE_MOUSE_INPUT, without ENABLE_QUICK_EDIT_MODE.
$inputMode = if ($Win32Mouse) { 0x90 } elseif ($Keyboard) { 0 } else { $vtInput }
$vtOutput = 1 -bor 2 -bor 4 # processed output, wrap at EOL, virtual terminal processing
if (![ProbeConsole]::SetConsoleMode($inputHandle, $inputMode) -or
    ![ProbeConsole]::SetConsoleMode([ProbeConsole]::GetStdHandle(-11), $vtOutput)) { throw 'Raw VT console required.' }
$esc = [char]27
if (($Composition -or $Mouse -or $InteractiveMouse) -and (![ProbeConsole]::SetConsoleCP(65001) -or [ProbeConsole]::GetConsoleCP() -ne 65001)) {
    throw 'UTF-8 console input required.'
}
$stdin = [Console]::OpenStandardInput()
function Status([string]$message) { [Console]::Write("$esc[H$esc[2K$message") }
function ExpectBytes([byte[]]$expected) {
    foreach ($byte in $expected) {
        if ($stdin.ReadByte() -ne $byte) { throw 'Unexpected input' }
    }
}
function Expect([string]$sequence) { ExpectBytes ([Text.Encoding]::ASCII.GetBytes($sequence)) }
if ($Composition) {
    Status 'IME READY'
    # UTF-8 U+65E5 U+672C, U+D55C, successful then refused dispatch,
    # U+5B57 twice (independent insert), and a paste sentinel. No echo.
    ExpectBytes (0xE6,0x97,0xA5, 0xE6,0x9C,0xAC, 0xED,0x95,0x9C)
    Expect "$esc[C$esc[C"
    ExpectBytes (0xE5,0xAD,0x97, 0xE5,0xAD,0x97, 33)
    Status 'IME DONE'
    exit 0
}
if ($Win32Mouse) {
    [Console]::Write("$esc[?1000;1006h")
    Status 'WIN32 MOUSE READY'
    [ProbeConsole]::ExpectMouse(1)
    [ProbeConsole]::ExpectMouse(0)
    Status 'WIN32 MOUSE DONE'
    exit 0
}
if ($InteractiveMouse) {
    [Console]::Write("$esc[?1002;1006h")
    Status 'SGR MOUSE READY'
    # Show only complete SGR reports, in a small ring so motion cannot scroll away the status.
    $count = 0
    $report = $null
    while (($byte = $stdin.ReadByte()) -ge 0) {
        if ($byte -eq 27) { $report = ''; continue }
        if ($byte -eq 113) { break } # q
        if ($null -eq $report) { continue }
        $report += [char]$byte
        if ($report -cmatch '^\[<[0-9]+;[0-9]+;[0-9]+[Mm]$') {
            $row = 3 + $count % [Math]::Max(1, [Math]::Min(8, [Console]::WindowHeight - 2))
            $count++
            [Console]::Write("$esc[$row;1H$esc[2K$count ESC$report")
            $report = $null
        } elseif ($report.Length -ge 32) { $report = $null }
    }
    Status 'MOUSE DONE'
    exit 0
}
if ($Mouse) {
    [Console]::Write("$esc[?1000h")
    Status 'LEGACY READY'
    # Left press/release at column 95, row 2. Column 96 must be silent:
    # the next packet is the column 3 sentinel, with no replacement bytes.
    ExpectBytes (27,91,77,32,127,34, 27,91,77,35,127,34)
    ExpectBytes (27,91,77,32,35,34, 27,91,77,35,35,34)
    [Console]::Write("$esc[?1005h")
    Status 'UTF8 READY'
    ExpectBytes (27,91,77,32,0xC2,0x80,34, 27,91,77,35,0xC2,0x80,34)
    [Console]::Write("$esc[?1006h$esc[?9001h")
    Status 'SGR READY'
    Expect "$esc[<0;96;2M$esc[<0;96;2m"
    Status 'MOUSE DONE'
    exit 0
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
            # Approval still runs the encoder: ESC becomes a space, without bracket framing.
            Expect 'a [201~b'
            Status 'PASTE approved'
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
