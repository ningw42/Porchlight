using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"
Add-Type -AssemblyName PresentationCore

# Only the operator sends pointer input. UIA range.Select() does not exercise native mouse release.
if ([Console]::IsInputRedirected -or (Read-Host 'This check replaces the clipboard. On a disposable desktop with clipboard sharing and history disabled, type YES to continue') -cne 'YES') {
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

function ToggleTerminalSwitch($id) {
    $settings = OpenSettings
    SelectSettingsPage $settings Terminal
    (SettingsToggle $settings $id).Toggle()
    CloseSettings $settings
}

function CheckOsc52($address, $pane, [bool]$enabled, [switch]$Unfocused) {
    $current = (WaitForTerminalText PaneHost $root @()).DocumentRange.GetEnclosingElement()
    if (!$pane.Equals($current)) { throw 'Changing clipboard permission replaced the native pane' }
    if ([PorchlightChrome]::GetForegroundWindow() -ne $hwnd -and ![PorchlightChrome]::SetForegroundWindow($hwnd)) {
        Write-Host 'Click the fixture title bar once and leave it active. Do not return here or press Enter yet.'
    }
    [void](WaitFor 'fixture to be in the foreground for clipboard probes' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
    if ($Unfocused) { (FindId SidebarToggle $root).SetFocus() } else { $pane.SetFocus() }
    $focusAddress = if (!$Unfocused) { $address }

    $sentinel = 'P'
    $lastWrite = 'Fixture λ'
    $writes = foreach ($word in 'first write', $lastWrite) {
        $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($word))
        "`e]52;c;$encoded`a"
    }
    $wantWrite = $enabled -and !$Unfocused
    foreach ($probe in @(
        @{ Vt = $writes -join ''; Writes = $wantWrite; Name = 'OSC 52 writes' },
        @{ Vt = "`e]52;c;?`a"; Writes = $false; Name = 'OSC 52 query' }
    )) {
        [Windows.Clipboard]::SetText($sentinel) # Never inspect or save the pre-test clipboard.
        [void](WaitFor "fixture focus before $($probe.Name)" {
            [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -and $state.activeAddress -ceq $address -and
                $state.focusedAddress -ceq $focusAddress -and $pane.Current.HasKeyboardFocus -eq (!$Unfocused)
        })
        # Only the trailing status request may reply. The peer rejects extra DATA without logging it.
        CursorProbe $address "$($probe.Vt)`e[5n" "`e[0n" "to render $($probe.Name) and reply only to the status request"
        if ($probe.Writes) {
            [void](WaitFor 'last OSC 52 write reached the clipboard' { [Windows.Clipboard]::GetText() -ceq $lastWrite })
            if ([Windows.Clipboard]::ContainsData([Windows.DataFormats]::Html) -or [Windows.Clipboard]::ContainsData([Windows.DataFormats]::Rtf)) {
                throw 'Expected plain text from OSC 52'
            }
        }
        # Render credit precedes a posted UI-thread writer. Don't pass on the initial sentinel or a transient write.
        $expected = if ($probe.Writes) { $lastWrite } else { $sentinel }
        if (!$root.GetCurrentPattern([WindowPattern]::Pattern).WaitForInputIdle(3000)) { throw 'Viewer did not go idle after clipboard probe' }
        $settle = [Diagnostics.Stopwatch]::StartNew()
        do {
            if ([Windows.Clipboard]::GetText() -cne $expected) { throw "Unexpected clipboard change after $($probe.Name) (enabled=$enabled, unfocused=$Unfocused)" }
            Start-Sleep -Milliseconds 50
        } while ($settle.ElapsedMilliseconds -lt 500)
    }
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
        CheckOsc52 $first $pane $false # Omitted permission.
        CheckMouseSelection $first ALPHA $false
        ToggleTerminalSwitch AllowOsc52ClipboardWriteSwitch
        CheckOsc52 $first $pane $true
        CheckOsc52 $first $pane $true -Unfocused
        CheckCopyShortcuts $first # Selection copying is off, so drag alone cannot satisfy the shortcut checks.
        ToggleTerminalSwitch AllowOsc52ClipboardWriteSwitch
        CheckOsc52 $first $pane $false
        ToggleTerminalSwitch CopyOnSelectionSwitch
        if (!$pane.Equals((WaitForTerminalText PaneHost $root KEYBOARD).DocumentRange.GetEnclosingElement())) { throw 'Copy on selection replaced the active pane' }
        CheckMouseSelection $first BRAVO $true
        ToggleTerminalSwitch AllowOsc52ClipboardWriteSwitch # Leave both switches on for the new mount and relaunch.
        SelectSpace core-local Personal $personal t75
        $newPane = (WaitForTerminalText PaneHost $root 'Fixture t75').DocumentRange.GetEnclosingElement()
        CheckOsc52 t75 $newPane $true
        CheckMouseSelection t75 CHARLIE $true
    }
    Invoke-SmokeFixture -SettingsPath $settingsPath -Test {
        if (!$state.activeAddress) { CommitTerminal $localWork t74 }
        $first = $state.activeAddress
        $pane = (WaitForTerminalText PaneHost $root "Fixture $first").DocumentRange.GetEnclosingElement()
        CheckOsc52 $first $pane $true
        CheckMouseSelection $first DELTA $true
        ToggleTerminalSwitch CopyOnSelectionSwitch
        if (!$pane.Equals((WaitForTerminalText PaneHost $root DELTA).DocumentRange.GetEnclosingElement())) { throw 'Disabling copy on selection replaced the active pane' }
        CheckMouseSelection $first ECHO $false
        ToggleTerminalSwitch AllowOsc52ClipboardWriteSwitch
        CheckCopyShortcuts $first
    }
    Invoke-SmokeFixture -SettingsPath $settingsPath -Test {
        if (!$state.activeAddress) { CommitTerminal $localWork t74 }
        $first = $state.activeAddress
        $pane = (WaitForTerminalText PaneHost $root "Fixture $first").DocumentRange.GetEnclosingElement()
        CheckOsc52 $first $pane $false # Explicit false after restart, not just the omitted default.
    }
} finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force } }
