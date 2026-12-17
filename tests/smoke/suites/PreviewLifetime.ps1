using namespace System.IO.Pipes
using namespace System.Windows.Automation
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

# A successful Close is not enough: provoke finalizers while the UI dispatcher is still alive.
$project = Join-Path $PSScriptRoot '../fixture/FinalizerProbe'
$hook = Join-Path $project 'bin/Debug/net10.0-windows10.0.26100.0/FinalizerProbe.dll'
& dotnet build (Join-Path $project 'FinalizerProbe.csproj') --nologo -v:q
if ($LASTEXITCODE) { throw 'Could not build fixture GC hook.' }

function Probe($command) {
    $writer.WriteLine($command)
    $response = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    if (!$response -or $response -like 'error:*') { throw "Settings probe ($command): $response" }
    if ($command -eq 'collect') { $response }
}

function SelectPreview($settings) {
    SelectSettingsPage $settings Terminal
    [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
}

function CheckSettingsLifetime($category, [switch]$viaTerminal) {
    Probe reset
    foreach ($cycle in 1..5) {
        $settings = OpenSettings
        if ($viaTerminal) {
            SelectPreview $settings
            Probe leaving
            SelectSettingsPage $settings Appearance
        } elseif ($category -eq 'Terminal') { SelectPreview $settings }
        elseif ($category -eq 'Notifications') { SelectSettingsPage $settings Notifications }
        Probe $category
        CloseSettings $settings
        Probe closed
    }
    $settings = $null
    [GC]::Collect(); [GC]::WaitForPendingFinalizers() # Release UIA client ranges before checking the viewer.
    $away = if ($viaTerminal) { 5 } else { 0 }
    $expected = "0/5 windows, 0/5 current pages, 0/$away navigated away"
    $scenario = if ($viaTerminal) { 'Terminal -> Appearance' } else { $category }
    # A low-priority dispatcher turn can still precede the last XAML transition's completion.
    [void](WaitForWithDetail "$scenario survivors: $expected" {
        param($capture)
        $capture.Last = Probe collect
        $capture.Last -ceq $expected
    })
    Write-Host "$scenario survivors: $expected"
}

$name = 'porchlight-gc-' + [guid]::NewGuid().ToString('N')
$control = [NamedPipeServerStream]::new($name, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
$Startup = 'Browse'
$cycleModes = 'System','Light','Dark'
$cycleBackdrops = 'Mica Alt','Mica','Acrylic','None'
try {
    $ready = $control.WaitForConnectionAsync()
    Invoke-SmokeFixture -ChildEnvironment @{ DOTNET_STARTUP_HOOKS=(Resolve-Path $hook).Path; PORCHLIGHT_TEST_GC_PIPE=$name } -Test {
        if (!$ready.Wait(5000)) { throw 'Fixture GC hook did not connect' }
        $reader = [IO.StreamReader]::new($control)
        $writer = [IO.StreamWriter]::new($control); $writer.AutoFlush = $true
        CheckSettingsLifetime Appearance
        CheckSettingsLifetime Terminal
        CheckSettingsLifetime Notifications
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
            [GC]::Collect(); [GC]::WaitForPendingFinalizers() # release the UIA client's ranges
            [void](Probe collect)
        }
        CommitTerminal $localWork t74 # The original gateway must still attach and repaint after the stress.
        Write-Host "16 preview teardown/finalizer cycles completed."

        # Fixture teardown closes MainWindow and requires exit code 0 while the preview is active.
        SelectPreview (OpenSettings)
    }
} finally { $control.Dispose() }
