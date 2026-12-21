# Run only from RealColdStart after it verifies the scratch daemon and its viewer.
using namespace System.Windows.Automation
. "$PSScriptRoot/Viewer.ps1"
. "$PSScriptRoot/SettingsWindow.ps1"

$python = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
$space = "sp$nonce"
$name = "colors-$nonce"
$wire = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, 'InOut', 'Asynchronous,CurrentUserOnly', 'Identification')
$reader = $terminal = $null
function Call($method, $params) {
    $script:sequence++
    Invoke-PipeRpc $wire $reader $sequence $method $params
}
function Owned {
    $record = Call terminal.get @{terminal=$terminal.address}
    if ($record.address -cne $terminal.address -or $record.name -cne $name -or $record.created_ms -ne $terminal.created_ms -or
        $record.labels.'porchlight.space' -cne $space -or $record.labels.'porchlight-smoke' -cne $nonce) {
        throw 'Color probe identity changed; refusing to act.'
    }
    $record
}
function SendProbeKey($stage, $key) {
    $text = WaitForTerminalText PaneHost $root "$stage $nonce"
    ActivateFixtureWindow
    $text.DocumentRange.GetEnclosingElement().SetFocus()
    $tab = FindId "TerminalTab-tab/$ownedCoreId/$($terminal.address)"
    if (!$tab -or !$tab.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -or (Owned).state -ne 'live') {
        throw 'Color probe is no longer selected.'
    }
    SendFixtureKey $root $key
}
try {
    $wire.Connect(3000)
    $reader = [IO.StreamReader]::new($wire)
    $sequence = 0
    $hello = Call hello @{generation=1}
    $status = Call server.status @{}
    if ($hello.core.id -cne $ownedCoreId -or $status.pid -ne $ownedPid -or $status.live -ne 0 -or
        !(Test-VerifiedProcessAlive $ownedPid $ownedStartTicks)) { throw 'Expected the empty scratch core.' }
    $settings = OpenSettings
    SelectColorMode $settings Dark
    CloseSettings $settings
    $terminal = Call terminal.run @{
        name=$name; argv=@($python,'-B',"$PSScriptRoot/colors.py",$nonce); no_parent=$true; no_notify=$true; wait=$false; keep=$false
        labels=@{'porchlight-smoke'=$nonce; 'porchlight.space'=$space}
    }
    $row = WaitFor 'private color probe space' { FindId "Space-$ownedCoreId/$space" }
    if ($row.Current.ProcessId -ne $viewer.Id -or (Owned).state -ne 'live') { throw 'Cannot select color probe.' }
    $row.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    SendProbeKey ready K
    [void](WaitForTerminalText PaneHost $root "Mocha $nonce")
    $settings = OpenSettings
    SelectColorMode $settings Light
    [void](WaitForTerminalText PaneHost $root "Latte $nonce")
    CloseSettings $settings
    SendProbeKey Latte Q
    [void](WaitFor 'color probe exit' { (Owned).state -eq 'finished' })
    'Passed: OSC 11 Mocha (1e1e/1e1e/2e2e), DEC 2031 light, OSC 11 Latte (efef/f1f1/f5f5).'
} finally {
    try {
        if ($terminal -and (Owned).state -eq 'live') { [void](Call terminal.kill @{terminal=$terminal.address}) }
    } finally {
        if ($reader) { $reader.Dispose() }
        $wire.Dispose()
    }
}
