using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function CheckFirstKeystroke($address) {
    [void](WaitFor 'MainWindow to regain foreground' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
    $state.expectInputByte = [byte][char]'k'
    SendFixtureKey $root 0x4b 0x25
    [void](WaitFor "first keystroke and focus-in on $address" {
        $null -eq $state.expectInputByte -and $state.activeAddress -ceq $address -and $state.focusedAddress -ceq $address
    })
}
function ReturnToMain {
    [void][PorchlightChrome]::SetForegroundWindow($hwnd)
    [void](WaitFor 'modeless return to MainWindow' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
}

function CloseOverSecondViewer($settings) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $Startup = 'Browse' # The second process provides a foreground window, not a second attachment.
    Invoke-SmokeFixture -Test {
        [void][PorchlightChrome]::SetForegroundWindow($settingsHwnd)
        [void](WaitFor 'Settings reactivated directly' { [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd })
        $settings.GetCurrentPattern([WindowPattern]::Pattern).Close()
        [void](WaitFor 'second process regains foreground' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
    }
}

# Establish the initial focus explicitly; startup focus is covered by the Spaces fixture.
$CheckFocus = $false
Invoke-SmokeFixture -Test {
    $CheckFocus = $true
    ReturnToMain
    if (!$startupTerminal) { CommitTerminal $localWork t74 }
    $first = $state.activeAddress
    $text = WaitForTerminalText PaneHost $root @("Fixture $first")
    $text.DocumentRange.GetEnclosingElement().SetFocus()
    CheckTerminalFocus $first
    [void](WaitFor "initial focus-in on $first" { $state.focusedAddress -ceq $first })
    $settings = OpenSettings
    [void](WaitFor 'terminal focus-out while Settings is active' { !$state.focusedAddress })
    CloseSettings $settings
    CheckFirstKeystroke $first

    # Leave Settings open, focus a different pane, then re-invoke the same Settings window.
    $settings = OpenSettings
    ReturnToMain
    SelectSpace core-local Personal $personal t75
    $null = OpenSettings
    SelectColorMode $settings Dark
    SelectSettingsPage $settings Terminal
    SetSteadyCursor $settings Bar
    CloseSettings $settings
    CheckFirstKeystroke t75

    # Put a second fixture-owned process immediately behind Settings (neither window owns it).
    $settings = OpenSettings
    CloseOverSecondViewer $settings
    ReturnToMain
    CheckFirstKeystroke t75

    # Starting at a non-terminal control must not hand the keyboard to the mounted pane.
    $sidebar = FindId SidebarToggle
    $sidebar.SetFocus()
    CloseSettings (OpenSettings)
    $button = SettingsButton
    [void](WaitFor 'non-terminal return to the Settings trigger' { $button.Current.HasKeyboardFocus })
    $sidebar.SetFocus()
    for ($i = 0; !$button.Current.HasKeyboardFocus -and $i -lt 32; $i++) {
        SendFixtureKey $root 0x09 0x0f # Tab through MainWindow's actual navigation order.
        Start-Sleep -Milliseconds 50
    }
    if (!$button.Current.HasKeyboardFocus) { throw 'Settings is not reachable by Tab' }
    SendFixtureKey $root 0x0d 0x1c # Enter on the focused trigger
    CloseSettings (WaitFor 'keyboard-opened Settings' { FindSettings })
    [void](WaitFor 'Settings trigger still keyboard focused' { $button.Current.HasKeyboardFocus })

    $settings = OpenSettings
    ReturnToMain
    $sidebar.SetFocus()
    CloseSettings $settings
    [void](WaitFor 'explicit sidebar focus preserved on modeless close' { $sidebar.Current.HasKeyboardFocus })

    # Detach while Settings remains open. Closing it must not try to focus the old control.
    $settings = OpenSettings
    ReturnToMain
    SelectSpace core-local Archive @{}
    CloseSettings $settings
    CheckScope core-local Archive @{}
    $null = OpenSettings # Fixture teardown closes MainWindow while Settings is open.
}
