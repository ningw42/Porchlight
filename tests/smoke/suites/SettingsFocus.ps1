using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function CheckFirstKeystroke($address) {
    [void](WaitFor 'MainWindow to regain foreground' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
    $state.expectInputByte = [byte][char]'k'
    SendFixtureKey $root K
    [void](WaitFor "first keystroke and focus-in on $address" {
        $null -eq $state.expectInputByte -and $state.activeAddress -ceq $address -and $state.focusedAddress -ceq $address
    })
}
function FocusFixturePane($address) {
    $text = WaitForTerminalText PaneHost $root @("Fixture $address")
    $text.DocumentRange.GetEnclosingElement().SetFocus()
    CheckTerminalFocus $address
    [void](WaitFor "focus-in on $address" { $state.focusedAddress -ceq $address })
}
function OpenFromPane($address) {
    FocusFixturePane $address
    $settings = OpenSettings
    [void](WaitFor "focus-out on $address" { !$state.focusedAddress })
    $settings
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
    $settings = OpenFromPane $first
    CloseSettings $settings
    CheckFirstKeystroke $first

    # Leave Settings open, focus a different pane, then re-invoke the same Settings window.
    $settings = OpenSettings
    ReturnToMain
    SelectSpace core-local Personal $personal t75
    $null = OpenFromPane t75
    SelectColorMode $settings Dark
    SelectBackdrop $settings None
    ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Frappe'
    SelectSettingsPage $settings Terminal
    SetSteadyCursor $settings Bar
    SelectIntenseTextStyle $settings Both
    $live = WaitForTerminalText PaneHost $root 'Fixture t75'
    $height = WaitFor 'initial row height on t75' { TerminalRowHeight $live 'Fixture' }
    $size = (FindId TerminalFontSize $settings).GetCurrentPattern([RangeValuePattern]::Pattern)
    $size.SetValue($size.Current.Value + 4)
    [void](WaitFor 'font size applied to t75' { (TerminalRowHeight $live 'Fixture') -gt $height })
    SelectScrollbarVisibility $settings Hidden
    [void](WaitForScrollbarGutter $live.DocumentRange.GetEnclosingElement() $false 'live t75')
    CloseSettings $settings
    CheckFirstKeystroke t75

    # Put a second fixture-owned process immediately behind Settings (neither window owns it).
    $settings = OpenFromPane t75
    CloseOverSecondViewer $settings
    ReturnToMain
    CheckFirstKeystroke t75

    # Starting at a non-terminal control must not hand the keyboard to the mounted pane.
    $sidebar = FindId SidebarToggle
    $sidebar.SetFocus()
    CloseSettings (OpenSettings)
    $button = SettingsButton
    [void](WaitFor 'non-terminal return to the Settings trigger' { $button.Current.HasKeyboardFocus })
    # Explicit UIA focus on the trigger is not itself an invocation from the pane.
    foreach ($key in 'Enter','Spacebar') {
        FocusFixturePane t75
        $button.SetFocus()
        [void](WaitFor 'explicit focus on Settings' { $button.Current.HasKeyboardFocus })
        SendFixtureKey $root $key
        CloseSettings (WaitFor "Settings opened by $key" { FindSettings })
        [void](WaitFor "explicit Settings focus preserved after $key" { $button.Current.HasKeyboardFocus })
    }
    FocusFixturePane t75
    $button.SetFocus()
    [void](WaitFor 'explicit automation focus before Invoke' { $button.Current.HasKeyboardFocus })
    CloseSettings (OpenSettings)
    [void](WaitFor 'already-focused automation trigger after Invoke' { $button.Current.HasKeyboardFocus })
    $sidebar.SetFocus()
    for ($i = 0; !$button.Current.HasKeyboardFocus -and $i -lt 32; $i++) {
        SendFixtureKey $root Tab # Tab through MainWindow's actual navigation order.
        Start-Sleep -Milliseconds 50
    }
    if (!$button.Current.HasKeyboardFocus) { throw 'Settings is not reachable by Tab' }
    SendFixtureKey $root Enter # Enter on the focused trigger
    CloseSettings (WaitFor 'keyboard-opened Settings' { FindSettings })
    [void](WaitFor 'Settings trigger still keyboard focused' { $button.Current.HasKeyboardFocus })

    $settings = OpenFromPane t75
    ReturnToMain
    $sidebar.SetFocus()
    CloseSettings $settings
    [void](WaitFor 'explicit sidebar focus preserved on modeless close' { $sidebar.Current.HasKeyboardFocus })

    # Detach while Settings remains open. Closing it must not try to focus the old control.
    $settings = OpenFromPane t75
    ReturnToMain
    SelectSpace core-local Archive @{}
    CloseSettings $settings
    CheckScope core-local Archive @{}

    # Unlike a space switch, the program can exit without any action in MainWindow.
    SelectSpace core-local Personal $personal t75
    $settings = OpenFromPane t75
    [void](WaitFor 'Settings category focused before program exit' { (FindId AppearanceCategory $settings).Current.HasKeyboardFocus })
    # Fence the opening focus notifications on the live stream before the fake peer retires its channel.
    CursorProbe t75 "`e[5n" "`e[0n" 'to answer a status query while Settings has focus'
    $state.catalogEdit.SetResult('exit-t75')
    $exitNotice = 'Program exited (code 0).'
    [void](WaitFor 'normal exit and removal of the mounted t75 while Settings is open' {
        (FindId Status).Current.Name -ceq $exitNotice -and (TabsMatch @() '') -and (PaneMatches $null '') -and
            !(FindId PaneHost).FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
    })
    CloseSettings $settings
    [void](WaitFor 'MainWindow active after terminal exit' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
    if ((FindId Status).Current.Name -cne $exitNotice) { throw 'Closing Settings replaced the normal program exit notice' }
    $null = OpenSettings # Fixture teardown closes MainWindow while Settings is open.
}
