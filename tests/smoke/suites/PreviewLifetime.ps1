using namespace System.IO.Pipes
using namespace System.Windows.Automation
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

# A successful Close is not enough: provoke finalizers while the UI dispatcher is still alive.
$project = Join-Path $PSScriptRoot '../fixture/FinalizerProbe/FinalizerProbe.csproj'
dotnet build $project -nologo -v:q
if ($LASTEXITCODE) { throw 'Could not build fixture GC hook.' }
$hook = dotnet msbuild $project -nologo -getProperty:TargetPath
if ($LASTEXITCODE -or $hook -isnot [string] -or $hook -notlike '*.dll' -or !(Test-Path -LiteralPath $hook -PathType Leaf)) {
    throw "Invalid fixture GC hook path: $hook"
}

function Probe($command) {
    $writer.WriteLine($command)
    $response = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    if (!$response -or $response -like 'error:*') { throw "Settings probe ($command): $response" }
    if ($command -eq 'collect') { return $response | ConvertFrom-Json }
    if ($response -cne 'ok') { throw "Unexpected reply to ${command}: $response" }
}

function Sweep {
    # Release UIA client ranges before collecting in the viewer.
    [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    Probe collect
}

function SelectPreview($settings) {
    SelectSettingsPage $settings Terminal
    [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
}

function CheckSettingsLifetime($category, [switch]$viaTerminal) {
    $cycles = 5
    Probe reset
    foreach ($cycle in 1..$cycles) {
        $settings = OpenSettings
        if ($viaTerminal) { SelectPreview $settings; Probe 'leaving Terminal' }
        if ($category -eq 'Terminal') { SelectPreview $settings } else { SelectSettingsPage $settings $category }
        if ($category -eq 'Shortcuts') {
            (FindId Shortcut_create_tab $settings).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
            [void](WaitFor 'open shortcut recorder at Settings teardown' { FindId RecorderField $settings })
        }
        Probe "current $category"
        CloseSettings $settings
        Probe closed
    }
    $settings = $null
    $expectedAway = if ($viaTerminal) { $cycles } else { 0 }
    $scenario = if ($viaTerminal) { "Terminal -> $category" } else { $category }
    # A low-priority dispatcher turn can still precede the last XAML transition's completion.
    $result = WaitForWithDetail "collection of $cycles closed $scenario windows and pages" {
        param($capture)
        $counts = Sweep
        $windows = $counts.windows; $pages = $counts.pages; $away = $counts.navigatedAway
        $capture.Last = "$($windows.alive)/$($windows.total) windows, $($pages.alive)/$($pages.total) current pages, $($away.alive)/$($away.total) navigated away"
        if ($windows.total -eq $cycles -and $pages.total -eq $cycles -and $away.total -eq $expectedAway -and
            $windows.alive -eq 0 -and $pages.alive -eq 0 -and $away.alive -eq 0) { $capture.Last }
    }
    Write-Host "$scenario survivors: $result"
}

$name = 'porchlight-gc-' + [guid]::NewGuid().ToString('N')
$control = [NamedPipeServerStream]::new($name, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
$Startup = 'Browse'
$cycleModes = 'System','Light','Dark'
$cycleBackdrops = 'Mica Alt','Mica','Acrylic','None'
try {
    $ready = $control.WaitForConnectionAsync()
    Invoke-SmokeFixture -ChildEnvironment @{ DOTNET_STARTUP_HOOKS=$hook; PORCHLIGHT_TEST_GC_PIPE=$name } -Test {
        if (!$ready.Wait(5000)) { throw 'Fixture GC hook did not connect' }
        $reader = [IO.StreamReader]::new($control)
        $writer = [IO.StreamWriter]::new($control); $writer.AutoFlush = $true
        CheckSettingsLifetime Appearance
        CheckSettingsLifetime Terminal
        CheckSettingsLifetime Notifications
        CheckSettingsLifetime Shortcuts
        CheckSettingsLifetime Appearance -viaTerminal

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
            SelectPreview $settings
            # Unload the preview alternately through page navigation and window destruction.
            if ($cycle % 2 -eq 0) { SelectSettingsPage $settings Appearance }
            CloseSettings $settings
            $settings = $null
            [void](Sweep)
        }
        CommitTerminal $localWork t74 # The original gateway must still attach and repaint after the stress.
        Write-Host "16 preview teardown/finalizer cycles completed."

        # Fixture teardown closes MainWindow and requires exit code 0 while the preview is active.
        SelectPreview (OpenSettings)
    }
} finally { $control.Dispose() }
