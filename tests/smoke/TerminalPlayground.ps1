#requires -Version 7.4
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

function Find-Control([string]$id) {
    $root.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id))
}

function Assert-Specimen([int]$run) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        if ($app.HasExited) { throw "Playground exited early: $($app.ExitCode)" }
        if ((Find-Control 'SpecimenRun').Current.Name -eq "Run $run") { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    $expected = @{
        SpecimenRun = "Run $run"
        GridSize = '80 × 30'
        CursorPosition = '10, 2'
        ScreenModes = 'Primary · BracketedPaste · Kitty 0 · Hold off'
        RowPreview = 'Hello, 界!'
        ProtocolReplies = 'ESC[3;11R'
        UserInput = '0 bytes'
    }
    foreach ($id in $expected.Keys) {
        $value = (Find-Control $id).Current.Name
        if ($value -cne $expected[$id]) { throw "$id`: expected '$($expected[$id])', got '$value'" }
    }
    Write-Host "Run $run passed: $($expected.GridSize), cursor $($expected.CursorPosition), $($expected.RowPreview), $($expected.ProtocolReplies)"
}

$app = Start-Process -FilePath (Get-Item -LiteralPath $Exe).FullName -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ($app.MainWindowHandle -eq [IntPtr]::Zero -and !$app.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
        $app.Refresh()
    }
    if ($app.MainWindowHandle -eq [IntPtr]::Zero) { throw "No Playground window. Exit: $($app.ExitCode)" }
    $root = [AutomationElement]::FromHandle($app.MainWindowHandle)
    Assert-Specimen 1
    (Find-Control 'ResetSpecimen').GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    Assert-Specimen 2
    if (!$app.CloseMainWindow() -or !$app.WaitForExit(10000) -or $app.ExitCode -ne 0) {
        throw 'Playground did not exit cleanly.'
    }
} finally {
    if (!$app.HasExited) { $app.Kill() }
    $app.Dispose()
}
