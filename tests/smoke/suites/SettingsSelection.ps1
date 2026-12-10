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
    (FindId CopyOnSelectionSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern).Toggle()
    CloseSettings $settings
}

Invoke-SmokeFixture -Test {
    if (!$state.activeAddress) { CommitTerminal $localWork t74 }
    $first = $state.activeAddress
    $pane = (WaitForTerminalText PaneHost $root "Fixture $first").DocumentRange.GetEnclosingElement()
    CheckMouseSelection $first ALPHA $false
    ToggleCopyOnSelection
    if (!$pane.Equals((WaitForTerminalText PaneHost $root ALPHA).DocumentRange.GetEnclosingElement())) { throw 'Copy on selection replaced the active pane' }
    CheckMouseSelection $first BRAVO $true
    SelectSpace core-local Personal $personal t75
    CheckMouseSelection t75 CHARLIE $true
    ToggleCopyOnSelection
    CheckMouseSelection t75 DELTA $false
}
