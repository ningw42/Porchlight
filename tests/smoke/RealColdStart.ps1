#requires -Version 7.4
# Opt-in isolated cold-start smoke check against a real local herdr-core installation.
# Uses a unique scratch HC_SESSION, XDG_STATE_HOME, and XDG_CONFIG_HOME, and stops only that scratch core in finally.
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'

$exe = (Resolve-Path "$PSScriptRoot/../../src/Porchlight.App/bin/x64/$Configuration/net10.0-windows10.0.26100.0/win-x64/Porchlight.exe").Path
$hcPath = (Get-Command herdr-core.exe, hc.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1)?.Source
if (!$hcPath) {
    $fallbackDirs = @(
        $(if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Programs\herdr-core' }),
        $(if ($env:USERPROFILE) { Join-Path $env:USERPROFILE '.cargo\bin' })
    ) | Where-Object { $_ }
    $hcPath = $(foreach ($dir in $fallbackDirs) {
        foreach ($name in 'herdr-core.exe','hc.exe') {
            $candidate = Join-Path $dir $name
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $candidate }
        }
    }) | Select-Object -First 1
}
if (!$hcPath) { throw 'Install herdr-core (PATH, %LOCALAPPDATA%\Programs\herdr-core, or %USERPROFILE%\.cargo\bin) before running RealColdStart.ps1.' }

Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PorchlightColdStartNative {
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint owner);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WaitNamedPipeW(string name, uint timeout);
}
'@

$nonce = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$session = "pl-cold-$nonce"
$scratch = Join-Path ([IO.Path]::GetTempPath()) "porchlight-coldstart-$nonce"
$xdgConfig = Join-Path $scratch 'config'
$xdgState = Join-Path $scratch 'state'
$appHome = Join-Path $scratch 'app'
New-Item -ItemType Directory -Path $xdgConfig, $xdgState, $appHome -Force | Out-Null

$user = -join (($env:USERNAME ?? '').ToCharArray() | Where-Object { [char]::IsAsciiLetterOrDigit($_) })
$pipeName = "herdr-core-$user-$session.sock"
$pipePath = "\\.\pipe\$pipeName"

function Test-PipeExists([string]$path) {
    if ([PorchlightColdStartNative]::WaitNamedPipeW($path, 1)) { return $true }
    $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
    return $err -ne 2 # ERROR_FILE_NOT_FOUND
}

function Invoke-Hello([string]$name) {
    $wire = [IO.Pipes.NamedPipeClientStream]::new('.', $name, 'InOut', 'Asynchronous,CurrentUserOnly', 'Identification')
    $reader = $null
    try {
        $wire.Connect(3000)
        $reader = [IO.StreamReader]::new($wire, [Text.UTF8Encoding]::new($false), $false, 4096, $true)
        $msg = '{"jsonrpc":"2.0","id":1,"method":"hello","params":{"generation":1}}' + "`n"
        $bytes = [Text.Encoding]::UTF8.GetBytes($msg)
        $wire.Write($bytes, 0, $bytes.Length)
        $wire.Flush()
        $line = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        $resp = $line | ConvertFrom-Json -Depth 16
        if ($resp.id -ne 1 -or $resp.error) { throw 'Scratch core rejected hello.' }
        return $resp.result
    } finally {
        if ($reader) { $reader.Dispose() }
        $wire.Dispose()
    }
}

function Set-ScratchEnvironment($envMap) {
    foreach ($drop in 'HC_SOCKET','HC_TERMINAL_SOCKET','HC_TERMINAL_ID','HC_SCOPE') {
        [void]$envMap.Remove($drop)
    }
    $envMap['HC_SESSION'] = $session
    $envMap['XDG_CONFIG_HOME'] = $xdgConfig
    $envMap['XDG_STATE_HOME'] = $xdgState
}

function Stop-ScratchCore {
    if (!(Test-PipeExists $pipePath)) { return }
    $psi = [Diagnostics.ProcessStartInfo]::new($hcPath)
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    Set-ScratchEnvironment $psi.Environment
    $psi.ArgumentList.Add('server')
    $psi.ArgumentList.Add('stop')
    $proc = [Diagnostics.Process]::Start($psi)
    try {
        [void]$proc.StandardOutput.ReadToEndAsync()
        [void]$proc.StandardError.ReadToEndAsync()
        if (!$proc.WaitForExit(15000)) {
            $proc.Kill($true)
            throw "Timed out stopping scratch herdr-core session $session."
        }
    } finally {
        $proc.Dispose()
    }
}

function Find-ById($within, [string]$id) {
    $within.FindFirst('Descendants', [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}

function Check-Owner([IntPtr]$hwnd, [int]$pidExpected) {
    [uint32]$owner = 0
    if ($hwnd -eq [IntPtr]::Zero -or ![PorchlightColdStartNative]::GetWindowThreadProcessId($hwnd, [ref]$owner) -or $owner -ne $pidExpected) {
        throw 'Wrong HWND owner.'
    }
}

if (Test-PipeExists $pipePath) { throw "Scratch pipe $pipePath already exists before launch." }

$viewer = $null
try {
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.UseShellExecute = $false
    Set-ScratchEnvironment $psi.Environment
    $psi.Environment['HERDR_APP_HOME'] = $appHome
    $psi.ArgumentList.Add('--browse')
    $psi.ArgumentList.Add('--no-settings')
    $psi.ArgumentList.Add('--no-sidebar-animation')

    $viewer = [Diagnostics.Process]::Start($psi)
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    $hwnd = [IntPtr]::Zero
    while ($hwnd -eq [IntPtr]::Zero) {
        if ($viewer.HasExited) { throw "Porchlight exited early ($($viewer.ExitCode)) waiting for window." }
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Timed out waiting for Porchlight HWND.' }
        $viewer.Refresh()
        $hwnd = $viewer.MainWindowHandle
        if ($hwnd -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 15 }
    }
    Check-Owner $hwnd $viewer.Id
    $root = [Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $toggle = $null
    while (!$toggle -and [DateTime]::UtcNow -lt $deadline) {
        if ($viewer.HasExited) { throw "Porchlight exited early ($($viewer.ExitCode)) waiting for sidebar toggle." }
        $toggle = Find-ById $root 'SidebarToggle'
        if (!$toggle) { Start-Sleep -Milliseconds 15 }
    }
    if (!$toggle) { throw 'Timed out waiting for SidebarToggle.' }
    $togglePattern = $toggle.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($togglePattern.Current.ToggleState -ne 'On') { $togglePattern.Toggle() }

    $sawStarting = $false
    $connectedGroupId = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($viewer.HasExited) { throw "Porchlight exited early ($($viewer.ExitCode)) during cold start." }

        $status = Find-ById $root 'Status'
        if ($status -and !$status.Current.IsOffscreen -and $status.Current.Name -ceq "Starting HerdR$([char]0x2026)") {
            $sawStarting = $true
        }

        $browser = Find-ById $root 'MachineBrowser'
        if ($browser) {
            $groups = $browser.FindAll('Descendants', [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::NameProperty, 'Local, connected'))
            foreach ($g in $groups) {
                $aid = $g.Current.AutomationId
                if ($g.Current.ProcessId -eq $viewer.Id -and !$g.Current.IsOffscreen -and $aid -like 'MachineGroup-*') {
                    $statusNow = Find-ById $root 'Status'
                    if (!$statusNow -or $statusNow.Current.IsOffscreen) {
                        $connectedGroupId = $aid.Substring('MachineGroup-'.Length)
                        break
                    }
                }
            }
            if ($connectedGroupId) { break }
        }
        Start-Sleep -Milliseconds 15
    }

    if (!$connectedGroupId) {
        $statusElem = Find-ById $root 'Status'
        $statusText = if ($statusElem) { $statusElem.Current.Name } else { '<missing>' }
        $pipeUp = Test-PipeExists $pipePath
        throw "Timed out waiting for Local, connected after cold start (sawStarting=$sawStarting, Status='$statusText', pipeUp=$pipeUp)."
    }
    if (!$sawStarting) {
        throw "Connected to $connectedGroupId, but never observed 'Starting HerdR…' during cold start."
    }

    $helloBefore = Invoke-Hello $pipeName
    if ($helloBefore.core.id -cne $connectedGroupId) {
        throw "Connected UI core ($connectedGroupId) did not match scratch pipe core ($($helloBefore.core.id))."
    }

    Check-Owner $viewer.MainWindowHandle $viewer.Id
    if (!$viewer.CloseMainWindow() -or !$viewer.WaitForExit(6000)) {
        throw 'Porchlight did not close cleanly after cold start.'
    }
    if ($viewer.ExitCode -ne 0) { throw "Unexpected Porchlight exit code $($viewer.ExitCode)." }

    # Verify the auto-started scratch daemon stays alive in the background after Porchlight exits.
    $helloAfter = Invoke-Hello $pipeName
    if ($helloAfter.core.id -cne $connectedGroupId) {
        throw "Scratch core identity changed after Porchlight closed ($($helloAfter.core.id) vs $connectedGroupId)."
    }

    "Passed: cold launch showed 'Starting HerdR…', connected to Local [$connectedGroupId] on $pipePath, and daemon survived Porchlight close."
} finally {
    if ($viewer -and !$viewer.HasExited) {
        try { $viewer.Kill(); [void]$viewer.WaitForExit(3000) } catch { }
    }
    if ($viewer) { $viewer.Dispose() }
    try {
        Stop-ScratchCore
        $stopDeadline = [DateTime]::UtcNow.AddSeconds(10)
        while ((Test-PipeExists $pipePath) -and [DateTime]::UtcNow -lt $stopDeadline) {
            Start-Sleep -Milliseconds 100
        }
    } finally {
        if (Test-Path -LiteralPath $scratch) {
            for ($i = 0; $i -lt 10; $i++) {
                try { Remove-Item -LiteralPath $scratch -Recurse -Force; break }
                catch { Start-Sleep -Milliseconds 150 }
            }
        }
    }
}
