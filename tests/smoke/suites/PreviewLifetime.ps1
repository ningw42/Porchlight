using namespace System.Windows.Automation
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function ReadGcStatus([string]$path) {
    $map = @{}
    foreach ($line in Get-Content -LiteralPath $path) {
        $parts = $line -split '=', 2
        if ($parts.Count -eq 2) { $map[$parts[0]] = $parts[1] }
    }
    [pscustomobject]@{
        Tracked = [int]$map['tracked']
        Attached = [int]$map['attached']
        MainOnly = ($map['mainOnly'] -eq 'True')
        ClosedHandlers = [int]$map['closedHandlers']
        Error = [string]$map['error']
    }
}

# A successful Close is not enough: provoke finalizers while the UI dispatcher is still alive
# and verify AppTheme attaches each SettingsWindow while open, unsubscribes Window.Closed on close,
# and drops every closed SettingsWindow reference across repeated open/close cycles.
$project = Join-Path $PSScriptRoot '../fixture/FinalizerProbe'
$hook = Join-Path $project 'bin/Debug/net10.0/FinalizerProbe.dll'
& dotnet build (Join-Path $project 'FinalizerProbe.csproj') --nologo -v:q
if ($LASTEXITCODE) { throw 'Could not build fixture GC hook.' }
$name = 'porchlight-gc-' + [guid]::NewGuid().ToString('N')
$statusFile = Join-Path ([IO.Path]::GetTempPath()) "$name-status.txt"
$request = [Threading.EventWaitHandle]::new($false,'AutoReset',$name)
$done = [Threading.EventWaitHandle]::new($false,'AutoReset',"$name-done")
$track = [Threading.EventWaitHandle]::new($false,'AutoReset',"$name-track")
$trackDone = [Threading.EventWaitHandle]::new($false,'AutoReset',"$name-track-done")
$Startup = 'Browse'
$cycleModes = 'System','Light','Dark'
try {
    Invoke-SmokeFixture -ChildEnvironment @{
        DOTNET_STARTUP_HOOKS = (Resolve-Path $hook).Path
        PORCHLIGHT_TEST_GC_EVENT = $name
        PORCHLIGHT_TEST_GC_STATUS = $statusFile
    } -Test {
        foreach ($cycle in 1..16) {
            # First isolate the preview; then sweep while a live pane and one retired pane exist.
            if ($cycle -eq 9) { CommitTerminal $localWork t74; CommitTerminal $localWork t76 }
            $settings = OpenSettings
            [void]$track.Set()
            [void](WaitFor "tracked SettingsWindow reference on cycle $cycle" { $trackDone.WaitOne(0) })
            $openStatus = ReadGcStatus $statusFile
            if ($openStatus.Error) { throw "Failed to inspect AppTheme on cycle ${cycle}: $($openStatus.Error)" }
            if ($openStatus.Tracked -ne $cycle -or $openStatus.Attached -ne 2 -or $openStatus.ClosedHandlers -ne 1) {
                throw "Unexpected open AppTheme state on cycle ${cycle}: $($openStatus | ConvertTo-Json -Compress)"
            }
            # Exercise live AppTheme switching across open/close/GC cycles (Light, Dark, System).
            SelectColorMode $settings $cycleModes[$cycle % 3]
            SelectSettingsPage $settings Terminal
            [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
            # Unload the preview alternately through page navigation and window destruction.
            if ($cycle % 2 -eq 0) { SelectSettingsPage $settings Appearance }
            CloseSettings $settings
            $settings = $null
            [GC]::Collect(); [GC]::WaitForPendingFinalizers() # release the UIA client's ranges
            [void]$request.Set()
            [void](WaitFor "fixture finalizer sweep after preview $cycle" { $done.WaitOne(0) })
            $closedStatus = ReadGcStatus $statusFile
            if ($closedStatus.Error) { throw "Failed to inspect AppTheme after close on cycle ${cycle}: $($closedStatus.Error)" }
            if ($closedStatus.Attached -ne 1 -or !$closedStatus.MainOnly -or $closedStatus.ClosedHandlers -ne 0) {
                throw "Closed SettingsWindow stayed attached/subscribed after cycle ${cycle}: $($closedStatus | ConvertTo-Json -Compress)"
            }
        }
        CommitTerminal $localWork t74 # The original gateway must still attach and repaint after the stress.
        Write-Host "16 preview teardown/finalizer cycles completed (tracked=16, attached=1 [MainWindow only], AppTheme Closed handlers=0)."
    }
} finally {
    $request.Dispose(); $done.Dispose(); $track.Dispose(); $trackDone.Dispose()
    if (Test-Path -LiteralPath $statusFile) { Remove-Item -LiteralPath $statusFile -Force -ErrorAction SilentlyContinue }
}
