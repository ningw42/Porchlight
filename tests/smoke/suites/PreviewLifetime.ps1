using namespace System.Windows.Automation
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

# A successful Close is not enough: provoke finalizers while the UI dispatcher is still alive.
$project = Join-Path $PSScriptRoot '../fixture/FinalizerProbe'
$hook = Join-Path $project 'bin/Debug/net10.0/FinalizerProbe.dll'
& dotnet build (Join-Path $project 'FinalizerProbe.csproj') --nologo -v:q
if ($LASTEXITCODE) { throw 'Could not build fixture GC hook.' }
$name = 'porchlight-gc-' + [guid]::NewGuid().ToString('N')
$request = [Threading.EventWaitHandle]::new($false,'AutoReset',$name)
$done = [Threading.EventWaitHandle]::new($false,'AutoReset',"$name-done")
$Startup = 'Browse'
$cycleModes = 'System','Light','Dark'
$cycleBackdrops = 'Mica Alt','Mica','Acrylic','None'
try {
    Invoke-SmokeFixture -ChildEnvironment @{ DOTNET_STARTUP_HOOKS=(Resolve-Path $hook).Path; PORCHLIGHT_TEST_GC_EVENT=$name } -Test {
        foreach ($cycle in 1..16) {
            # First isolate the preview; then sweep while a live pane and one retired pane exist.
            if ($cycle -eq 9) {
                CommitTerminal $localWork t74; CommitTerminal $localWork t76
                SendCatalogEdit stream-end t74 @{reason='holder_lost'}
                CheckScope core-local Work $localWork t76
            }
            $settings = OpenSettings
            # Exercise live AppTheme color mode and backdrop switching across open/close/GC cycles.
            SelectColorMode $settings $cycleModes[$cycle % 3]
            SelectBackdrop $settings $cycleBackdrops[$cycle % 4]
            SelectSettingsPage $settings Terminal
            [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
            # Unload the preview alternately through page navigation and window destruction.
            if ($cycle % 2 -eq 0) { SelectSettingsPage $settings Appearance }
            CloseSettings $settings
            $settings = $null
            [GC]::Collect(); [GC]::WaitForPendingFinalizers() # release the UIA client's ranges
            [void]$request.Set()
            [void](WaitFor "fixture finalizer sweep after preview $cycle" { $done.WaitOne(0) })
        }
        CommitTerminal $localWork t74 # The original gateway must still attach and repaint after the stress.
        Write-Host "16 preview teardown/finalizer cycles completed."
    }
} finally { $request.Dispose(); $done.Dispose() }
