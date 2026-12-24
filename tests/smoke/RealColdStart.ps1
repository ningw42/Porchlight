#requires -Version 7.4
# Opt-in isolated cold-start smoke check against a real local herdr-core installation.
# Uses a unique scratch HC_SESSION, XDG_STATE_HOME, and XDG_CONFIG_HOME.
# Stops ONLY the verified scratch core via direct RPC on its original pipe, and retains scratch state on uncertain teardown.
[CmdletBinding()]
param(
    [switch]$CheckDisplay,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [ValidateSet('ARM64','x64')][string]$Platform = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture
)
$ErrorActionPreference = 'Stop'

$exe = & "$PSScriptRoot/Resolve-PorchlightExe.ps1" -Platform $Platform -Configuration $Configuration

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
New-Item -ItemType Directory -Path $xdgConfig, $xdgState -Force | Out-Null

$user = -join (($env:USERNAME ?? '').ToCharArray() | Where-Object { [char]::IsAsciiLetterOrDigit($_) })
$pipeName = "herdr-core-$user-$session.sock"
$pipePath = "\\.\pipe\$pipeName"

if ($env:HC_TERMINAL_SOCKET -and $env:HC_TERMINAL_SOCKET -ieq $pipePath) {
    throw "Scratch pipe $pipePath unexpectedly matches caller HC_TERMINAL_SOCKET; refusing to proceed."
}

function Test-PipeExists([string]$path) {
    if ([PorchlightColdStartNative]::WaitNamedPipeW($path, 1)) { return $true }
    $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
    return $err -ne 2 # ERROR_FILE_NOT_FOUND
}

function Invoke-PipeRpc([IO.Pipes.NamedPipeClientStream]$wire, [IO.StreamReader]$reader, [int]$id, [string]$method, [hashtable]$params) {
    $msg = (@{ jsonrpc = '2.0'; id = $id; method = $method; params = $params } | ConvertTo-Json -Depth 8 -Compress) + "`n"
    $bytes = [Text.Encoding]::UTF8.GetBytes($msg)
    $wire.Write($bytes, 0, $bytes.Length)
    $wire.Flush()
    $line = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    if ($null -eq $line) { throw "Pipe closed while awaiting reply to $method." }
    $resp = $line | ConvertFrom-Json -Depth 16
    if ($resp.id -ne $id -or $resp.error) { throw "Core refused $method on $pipePath." }
    return $resp.result
}

function Read-ScratchIdentity {
    $wire = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, 'InOut', 'Asynchronous,CurrentUserOnly', 'Identification')
    $reader = $null
    try {
        $wire.Connect(3000)
        $reader = [IO.StreamReader]::new($wire, [Text.UTF8Encoding]::new($false), $false, 4096, $true)
        $hello = Invoke-PipeRpc $wire $reader 1 'hello' @{ generation = 1 }
        $status = Invoke-PipeRpc $wire $reader 2 'server.status' @{}
        return @{ Hello = $hello; Status = $status }
    } finally {
        if ($reader) { $reader.Dispose() }
        $wire.Dispose()
    }
}

function Test-VerifiedProcessAlive([int]$pidToCheck, [long]$expectedStartTicks) {
    try {
        $p = [Diagnostics.Process]::GetProcessById($pidToCheck)
        try {
            $h = $p.SafeHandle
            return !$h.IsInvalid -and !$h.IsClosed -and !$p.HasExited -and $p.StartTime.ToUniversalTime().Ticks -eq $expectedStartTicks
        } finally {
            $p.Dispose()
        }
    } catch {
        return $false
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
$viewerLaunched = $false
$ownedCoreId = $null
$ownedPid = $null
$ownedStartTicks = $null
$mainFailed = $false

try {
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.UseShellExecute = $false
    Set-ScratchEnvironment $psi.Environment
    $psi.ArgumentList.Add('--browse')
    $psi.ArgumentList.Add('--no-settings')
    $psi.ArgumentList.Add('--no-notifications')
    $psi.ArgumentList.Add('--no-sidebar-animation')

    $viewerLaunched = $true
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

    $localHostName = [System.Net.Dns]::GetHostName()
    $startingStatus = 'Starting herdr-core…'
    $sawStarting = $false
    $connectedGroupId = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($viewer.HasExited) { throw "Porchlight exited early ($($viewer.ExitCode)) during cold start." }

        $status = Find-ById $root 'Status'
        if ($status -and !$status.Current.IsOffscreen -and $status.Current.Name -ceq $startingStatus) {
            $sawStarting = $true
        }

        $browser = Find-ById $root 'MachineBrowser'
        if ($browser) {
            $groups = $browser.FindAll('Descendants', [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::NameProperty, "$localHostName, connected"))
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
        throw "Timed out waiting for $localHostName, connected after cold start (sawStarting=$sawStarting, Status='$statusText', pipeUp=$pipeUp)."
    }

    # Verify identity on the original scratch pipe and scratch state directory before recording ownership.
    $before = Read-ScratchIdentity
    $coreId = $before.Hello.core.id
    $corePid = [int]$before.Status.pid
    if (!$coreId -or $coreId -cne $connectedGroupId -or $before.Status.core.id -cne $coreId) {
        throw "Connected UI core ($connectedGroupId) did not match scratch pipe identity ($coreId / $($before.Status.core.id)); refusing to claim ownership."
    }
    if ($corePid -le 0 -or $before.Status.live -ne 0 -or $before.Status.finished -ne 0) {
        throw "Unexpected scratch core state (pid=$corePid, live=$($before.Status.live), finished=$($before.Status.finished)); refusing to claim ownership."
    }
    if (!(Get-ChildItem -LiteralPath $xdgState -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1)) {
        throw "Scratch state directory $xdgState is empty; refusing to claim ownership of $pipePath."
    }
    $procHandle = [Diagnostics.Process]::GetProcessById($corePid)
    try {
        $startTicks = $procHandle.StartTime.ToUniversalTime().Ticks
    } finally {
        $procHandle.Dispose()
    }
    $ownedCoreId = $coreId
    $ownedPid = $corePid
    $ownedStartTicks = $startTicks

    if (!$sawStarting) {
        throw "Connected to $connectedGroupId, but never observed '$startingStatus' during cold start."
    }

    if ($CheckDisplay) { & "$PSScriptRoot/fixture/RealDisplay.ps1" }

    Check-Owner $viewer.MainWindowHandle $viewer.Id
    if (!$viewer.CloseMainWindow() -or !$viewer.WaitForExit(6000)) {
        throw 'Porchlight did not close cleanly after cold start.'
    }
    if ($viewer.ExitCode -ne 0) { throw "Unexpected Porchlight exit code $($viewer.ExitCode)." }

    # Verify the auto-started scratch daemon stays alive with the same identity and PID after Porchlight exits.
    $after = Read-ScratchIdentity
    if ($after.Hello.core.id -cne $ownedCoreId -or [int]$after.Status.pid -ne $ownedPid) {
        throw "Scratch core identity changed after Porchlight closed ($($after.Hello.core.id)/$($after.Status.pid) vs $ownedCoreId/$ownedPid)."
    }

    "Passed: cold launch showed '$startingStatus', connected to $localHostName [$ownedCoreId, PID $ownedPid] on $pipePath, and daemon survived Porchlight close."
} catch {
    $mainFailed = $true
    throw
} finally {
    if ($viewer -and !$viewer.HasExited) {
        try { $viewer.Kill(); [void]$viewer.WaitForExit(3000) } catch { }
    }
    if ($viewer) { $viewer.Dispose() }

    $teardownError = $null
    $canDeleteScratch = $false

    if ($ownedCoreId -and $ownedPid -and $ownedStartTicks) {
        if (!(Test-PipeExists $pipePath)) {
            $canDeleteScratch = !(Test-VerifiedProcessAlive $ownedPid $ownedStartTicks)
            if (!$canDeleteScratch) {
                $teardownError = "Scratch pipe $pipePath disappeared, but verified PID $ownedPid is still alive. Scratch state retained at $scratch."
            }
        } else {
            # Re-verify ownership on the original pipe immediately before sending server.stop on that same connection.
            $wire = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, 'InOut', 'Asynchronous,CurrentUserOnly', 'Identification')
            $reader = $null
            try {
                $wire.Connect(3000)
                $reader = [IO.StreamReader]::new($wire, [Text.UTF8Encoding]::new($false), $false, 4096, $true)
                $helloNow = Invoke-PipeRpc $wire $reader 1 'hello' @{ generation = 1 }
                $statusNow = Invoke-PipeRpc $wire $reader 2 'server.status' @{}
                $pidMatches = ([int]$statusNow.pid -eq $ownedPid) -and (Test-VerifiedProcessAlive $ownedPid $ownedStartTicks)
                if ($helloNow.core.id -cne $ownedCoreId -or $statusNow.core.id -cne $ownedCoreId -or !$pidMatches -or $statusNow.live -ne 0) {
                    $teardownError = "Ownership re-verification failed on $pipePath (expected $ownedCoreId/$ownedPid, observed $($helloNow.core.id)/$($statusNow.pid), live=$($statusNow.live)); skipped server.stop and retained scratch state at $scratch."
                } else {
                    $stopReply = Invoke-PipeRpc $wire $reader 3 'server.stop' @{}
                    if (!$stopReply.stopped) {
                        $teardownError = "server.stop returned stopped=$($stopReply.stopped) for $ownedCoreId on $pipePath; retained scratch state at $scratch."
                    }
                }
            } catch {
                $teardownError = "Failed during verified teardown of $pipePath ($ownedCoreId, PID $ownedPid): $($_.Exception.Message). Scratch state retained at $scratch."
            } finally {
                if ($reader) { $reader.Dispose() }
                $wire.Dispose()
            }

            if (!$teardownError) {
                $stopDeadline = [DateTime]::UtcNow.AddSeconds(10)
                while (((Test-PipeExists $pipePath) -or (Test-VerifiedProcessAlive $ownedPid $ownedStartTicks)) -and [DateTime]::UtcNow -lt $stopDeadline) {
                    Start-Sleep -Milliseconds 100
                }
                $pipeStillExists = Test-PipeExists $pipePath
                $procStillAlive = Test-VerifiedProcessAlive $ownedPid $ownedStartTicks
                if ($pipeStillExists -or $procStillAlive) {
                    $teardownError = "Scratch core [$ownedCoreId, PID $ownedPid] on $pipePath did not fully exit after server.stop (pipeExists=$pipeStillExists, procAlive=$procStillAlive). Scratch state retained at $scratch; recover manually."
                } else {
                    $canDeleteScratch = $true
                }
            }
        }
    } else {
        # Ownership was never verified (early failure or identity mismatch): never stop an unverified listener.
        # Once Porchlight was launched, a daemon may still be initializing scratch state even if the pipe is
        # not listening at this instant, so retain scratch state for manual review.
        if ($viewerLaunched) {
            $pipeNow = Test-PipeExists $pipePath
            $teardownError = "Failure occurred after launch without verified core ownership (pipeExists=$pipeNow at $pipePath); skipped server.stop and retained scratch state at $scratch for manual inspection."
        } else {
            $canDeleteScratch = $true
        }
    }

    if ($canDeleteScratch -and (Test-Path -LiteralPath $scratch)) {
        for ($i = 0; $i -lt 10; $i++) {
            try { Remove-Item -LiteralPath $scratch -Recurse -Force; break }
            catch { Start-Sleep -Milliseconds 150 }
        }
    }

    if ($teardownError) {
        if ($mainFailed) { Write-Error $teardownError }
        else { throw $teardownError }
    }
}
