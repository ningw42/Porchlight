using namespace System.Windows.Automation

# Launch without a listener on the private pipe, for synchronous launch errors and settings-only sessions.
function Invoke-OfflineFixture(
    [string]$SettingsPath,
    [Parameter(Mandatory)][scriptblock]$TestAndClose,
    [hashtable]$ChildEnvironment = @{}, [string[]]$ExtraArguments = @(), $NotificationLog = $null, [switch]$ExpectRelaunch) {
    $name = 'porchlight-smoke-offline-' + [guid]::NewGuid().ToString('N')
    $peer = [pscustomobject]@{ State = 'Running' }
    $viewer = $root = $null
    try {
        $start = New-FixtureStartInfo $name $SettingsPath $NotificationLog $ChildEnvironment
        foreach ($arg in $ExtraArguments) { $start.ArgumentList.Add($arg) }
        $viewer = [Diagnostics.Process]::Start($start)
        if ($ExpectRelaunch) {
            if (!$viewer.WaitForExit(5000) -or $viewer.ExitCode -ne 0) { throw 'Orphan activation process did not exit cleanly' }
            $child = @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $($viewer.Id)" | Where-Object {
                $_.ExecutablePath -eq $exePath -and $_.CommandLine.Contains("--pipe=\\.\pipe\$name")
            })
            if ($child.Count -ne 1) { throw 'Expected one relaunched fixture on the original private pipe' }
            $viewer.Dispose(); $viewer = [Diagnostics.Process]::GetProcessById($child[0].ProcessId)
            $null = $viewer.Handle # Keep the adopted process handle open to read its exit code after close.
            if ($child[0].CommandLine -match '----AppNotificationActivated:|-Embedding') { throw 'Windows can still see an orphan activation marker' }
        }
        $root = WaitForFixtureWindow
        $hwnd = [IntPtr]$root.Current.NativeWindowHandle
        $toggle = Pattern SidebarToggle ([TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne 'On') { $toggle.Toggle() }

        & $TestAndClose

        if (!$viewer.WaitForExit(5000)) { throw 'Offline viewer did not close normally' }
        if ($viewer.ExitCode -ne 0) { throw "Offline viewer exit code $($viewer.ExitCode)" }
    } finally {
        try {
            if ($viewer -and !$viewer.HasExited) { $viewer.Kill(); $viewer.WaitForExit() }
        } finally {
            if ($viewer) { $viewer.Dispose() }
        }
    }
}
