using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"
Add-Type -AssemblyName PresentationCore

# Only the operator sends pointer input. UIA range.Select() does not exercise native mouse release.
if ([Console]::IsInputRedirected -or (Read-Host 'This check replaces the clipboard. In a disposable desktop, type YES to continue') -cne 'YES') {
    throw 'SettingsSelection requires an attended desktop with a disposable clipboard'
}

function CheckMouseSelection($address, $word, [bool]$enabled) {
    CursorProbe $address "`e[2J`e[H  $word  `r`n" '' 'to display the selection target'
    $text = WaitForTerminalText PaneHost $root $word
    [Windows.Clipboard]::SetText('P')
    $null = Read-Host "In the fixture pane, drag to select just $word and release. Return here and press Enter"
    [void](WaitFor 'mouse selection retained on release' { $text.GetSelection()[0].GetText(-1) -ceq $word })
    $expected = if ($enabled) { $word } else { 'P' }
    if ([Windows.Clipboard]::GetText() -cne $expected) { throw 'Unexpected clipboard after mouse release' }
    if ([Windows.Clipboard]::ContainsData([Windows.DataFormats]::Html) -or [Windows.Clipboard]::ContainsData([Windows.DataFormats]::Rtf)) {
        throw 'Expected plain text, not formatted clipboard data'
    }

    # Distinguish paste from copying the selection again. The peer rejects any unsolicited input.
    if ($enabled) {
        [Windows.Clipboard]::SetText('P')
        $state.expectInputByte = [byte][char]'P'
    }
    $null = Read-Host 'Right-click the highlighted selection once in the fixture. Return here and press Enter'
    [void](WaitFor 'right-click cleared the selection' { !$text.GetSelection()[0].GetText(-1) })
    if ($enabled) {
        [void](WaitFor 'right-click pasted the clipboard marker' { $null -eq $state.expectInputByte })
    } elseif ([Windows.Clipboard]::GetText() -cne $word) { throw 'Right-click did not copy the selection' }
}

function ToggleCopyOnSelection {
    $settings = OpenSettings
    SelectSettingsPage $settings Terminal
    (CopyOnSelectionToggle $settings).Toggle()
    CloseSettings $settings
}

function CheckCopyShortcuts($address) {
    CursorProbe $address "`e[2J`e[H  KEYBOARD  `r`n" '' 'to display the keyboard copy target'
    foreach ($keys in 'Ctrl+Shift+C','Ctrl+C') {
        [Windows.Clipboard]::SetText('P')
        $null = Read-Host "Select KEYBOARD in the fixture, press $keys, then return here and press Enter"
        if ([Windows.Clipboard]::GetText() -cne 'KEYBOARD') { throw "$keys did not copy the selection" }
    }
    [Windows.Clipboard]::SetText('P')
    $state.expectInputByte = [byte][char]'P'
    $null = Read-Host 'Press Ctrl+V in the fixture pane, then return here and press Enter'
    [void](WaitFor 'Ctrl+V pasted the clipboard marker' { $null -eq $state.expectInputByte })
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-selection-' + [guid]::NewGuid())
$settingsPath = Join-Path $scratch settings.toml
try {
    Invoke-SmokeFixture -SettingsPath $settingsPath -Test {
        if (!$state.activeAddress) { CommitTerminal $localWork t74 }
        $first = $state.activeAddress
        $pane = (WaitForTerminalText PaneHost $root "Fixture $first").DocumentRange.GetEnclosingElement()
        CheckMouseSelection $first ALPHA $false
        ToggleCopyOnSelection
        if (!$pane.Equals((WaitForTerminalText PaneHost $root ALPHA).DocumentRange.GetEnclosingElement())) { throw 'Copy on selection replaced the active pane' }
        CheckMouseSelection $first BRAVO $true
        SelectSpace core-local Personal $personal t75
        CheckMouseSelection t75 CHARLIE $true
    }
    Invoke-SmokeFixture -SettingsPath $settingsPath -Test {
        if (!$state.activeAddress) { CommitTerminal $localWork t74 }
        $first = $state.activeAddress
        CheckMouseSelection $first DELTA $true
        $pane = (WaitForTerminalText PaneHost $root DELTA).DocumentRange.GetEnclosingElement()
        ToggleCopyOnSelection
        if (!$pane.Equals((WaitForTerminalText PaneHost $root DELTA).DocumentRange.GetEnclosingElement())) { throw 'Disabling copy on selection replaced the active pane' }
        CheckMouseSelection $first ECHO $false
        CheckCopyShortcuts $first
    }
} finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force } }
